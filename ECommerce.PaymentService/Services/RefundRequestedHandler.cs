using ECommerce.Contracts.Messaging;
using ECommerce.Contracts.Payments;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Messaging;
using ECommerce.PaymentService.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ECommerce.PaymentService.Services;

public enum RefundCommandDisposition
{
    /// <summary>The refund is final (or was already final): acknowledge.</summary>
    Ack,

    /// <summary>The outcome is not known yet: try again after a delay.</summary>
    Retry,

    /// <summary>The command can never succeed as sent: move it to the DLQ.</summary>
    DeadLetter
}

/// <summary>
/// Handles one <c>refund.requested</c> command. It keeps no message state:
/// the refund id is the idempotency key, and the stored refund decides what
/// a repeated command does (resume a pending refund, or acknowledge a final
/// one without calling the provider). Outcome events are written by
/// <see cref="RefundService"/> with the first final status.
/// </summary>
public sealed class RefundRequestedHandler(
    PaymentDbContext dbContext,
    IRefundService refundService,
    IOptions<RefundRequestsOptions> options,
    ILogger<RefundRequestedHandler> logger)
{
    public async Task<RefundCommandDisposition> HandleAsync(
        string? messageIdHeader,
        string? type,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        if (!RefundRequestEnvelope.TryRead(messageIdHeader, type, body.Span, out var command, out var error))
        {
            logger.LogWarning(
                "Refund command {MessageId} is invalid and is dead-lettered: {Reason}",
                messageIdHeader,
                error);

            return RefundCommandDisposition.DeadLetter;
        }

        return await HandleAsync(command!, cancellationToken);
    }

    public async Task<RefundCommandDisposition> HandleAsync(
        RefundRequested command,
        CancellationToken cancellationToken)
    {
        var paymentOrderId = await dbContext.Payments
            .AsNoTracking()
            .Where(payment => payment.Id == command.PaymentId)
            .Select(payment => (int?)payment.OrderId)
            .SingleOrDefaultAsync(cancellationToken);

        if (paymentOrderId is null)
            return Reject(command, RefundRejectionCodes.PaymentNotFound);

        if (paymentOrderId != command.OrderId)
        {
            logger.LogError(
                "Refund command {MessageId} for refund {RefundId} names order {OrderId}, " +
                "but payment {PaymentId} belongs to order {PaymentOrderId}. Dead-lettered.",
                command.MessageId,
                command.RefundId,
                command.OrderId,
                command.PaymentId,
                paymentOrderId);

            return RefundCommandDisposition.DeadLetter;
        }

        RefundRequestResult result;

        using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            attempt.CancelAfter(options.Value.ProviderCallTimeout);

            try
            {
                result = await refundService.RequestRefundAsync(
                    command.PaymentId,
                    command.RefundId,
                    command.Amount,
                    command.Currency,
                    attempt.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception,
                    "Refund command {MessageId} for refund {RefundId} failed; the outcome is unknown and it will be retried.",
                    command.MessageId,
                    command.RefundId);

                return RefundCommandDisposition.Retry;
            }
        }

        var disposition = DispositionFor(result);

        switch (disposition)
        {
            case RefundCommandDisposition.Ack:
                logger.LogInformation(
                    "Refund command {MessageId}: refund {RefundId} is {Status}.",
                    command.MessageId,
                    command.RefundId,
                    result.Refund!.Status);
                break;

            case RefundCommandDisposition.Retry:
                logger.LogWarning(
                    "Refund command {MessageId}: refund {RefundId} is still pending and will be retried.",
                    command.MessageId,
                    command.RefundId);
                break;

            default:
                return Reject(command, RejectionCodeOf(result.Status));
        }

        return disposition;
    }

    /// <summary>Maps a refund service result to what happens to the command.</summary>
    public static RefundCommandDisposition DispositionFor(RefundRequestResult result) =>
        result.Status switch
        {
            RefundRequestStatus.Created or RefundRequestStatus.Existing => result.Refund?.Status switch
            {
                RefundStatus.Succeeded or RefundStatus.Failed => RefundCommandDisposition.Ack,
                RefundStatus.Pending => RefundCommandDisposition.Retry,
                _ => throw new InvalidOperationException(
                    $"A {result.Status} refund result carries no refund.")
            },

            RefundRequestStatus.PaymentNotFound or
            RefundRequestStatus.ParametersMismatch or
            RefundRequestStatus.PaymentNotRefundable or
            RefundRequestStatus.CurrencyMismatch => RefundCommandDisposition.DeadLetter,

            _ => throw new InvalidOperationException(
                $"Unknown refund request status {result.Status}.")
        };

    private static string RejectionCodeOf(RefundRequestStatus status) => status switch
    {
        RefundRequestStatus.PaymentNotFound => RefundRejectionCodes.PaymentNotFound,
        RefundRequestStatus.ParametersMismatch => RefundRejectionCodes.ParametersMismatch,
        RefundRequestStatus.PaymentNotRefundable => RefundRejectionCodes.PaymentNotRefundable,
        RefundRequestStatus.CurrencyMismatch => RefundRejectionCodes.CurrencyMismatch,
        _ => status.ToString()
    };

    /// <summary>
    /// The services disagree about the payment or the refund: nothing is
    /// stored and no outcome is announced, so a corrected command can still
    /// be redriven from the DLQ.
    /// </summary>
    private RefundCommandDisposition Reject(RefundRequested command, string code)
    {
        logger.LogError(
            "Refund command {MessageId} for refund {RefundId} of payment {PaymentId} (order {OrderId}, " +
            "{Amount} {Currency}) is rejected with {RejectionCode} and dead-lettered.",
            command.MessageId,
            command.RefundId,
            command.PaymentId,
            command.OrderId,
            command.Amount,
            command.Currency,
            code);

        return RefundCommandDisposition.DeadLetter;
    }
}
