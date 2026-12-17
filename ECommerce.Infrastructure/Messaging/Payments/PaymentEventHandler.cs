using System.Data;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Inbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ECommerce.Infrastructure.Messaging.Payments;

/// <summary>
/// Applies payment results to orders. Each event is handled in one
/// serializable transaction: inbox check, conditional order update, inbox
/// record. Events are matched against the order's current payment attempt,
/// so late or duplicated events of an earlier attempt cannot change it.
/// </summary>
public sealed class PaymentEventHandler(
    ECommerceDbContext dbContext,
    IOrderRepository orderRepository,
    ILogger<PaymentEventHandler> logger)
{
    public async Task<PaymentEventHandlingResult> HandleAsync(
        PaymentSucceeded message,
        CancellationToken cancellationToken)
    {
        if (message.PaidAtUtc == default ||
            message.PaidAtUtc.Kind != DateTimeKind.Utc ||
            !HasValidEnvelope(
                message.MessageId,
                message.PaymentId,
                message.OrderId,
                message.Amount,
                message.Currency,
                message.OccurredAtUtc))
        {
            return PaymentEventHandlingResult.InvalidPayload;
        }

        var paidAtUtc = new DateTimeOffset(message.PaidAtUtc);

        return await HandleInTransactionAsync(
            message.MessageId,
            nameof(PaymentSucceeded),
            async () =>
            {
                var currencyMatches = string.Equals(
                    message.Currency,
                    PaymentDefaults.Currency,
                    StringComparison.Ordinal);

                if (currencyMatches &&
                    await orderRepository.TryMarkPaymentSucceededAsync(
                        message.OrderId,
                        message.PaymentId,
                        message.Amount,
                        paidAtUtc,
                        cancellationToken))
                {
                    return PaymentEventHandlingResult.Processed;
                }

                var order = await dbContext.Orders
                    .AsNoTracking()
                    .SingleOrDefaultAsync(
                        order => order.Id == message.OrderId,
                        cancellationToken);

                if (order is null)
                    return PaymentEventHandlingResult.OrderNotFound;

                // Paid once: later refunds move it to (partially) refunded,
                // and the same payment event can still be redelivered.
                if (currencyMatches &&
                    order.PaymentStatus is OrderPaymentStatus.Paid
                        or OrderPaymentStatus.PartiallyRefunded
                        or OrderPaymentStatus.Refunded &&
                    order.PaymentId == message.PaymentId &&
                    order.PaidAtUtc == paidAtUtc &&
                    order.TotalAmount == message.Amount)
                {
                    return PaymentEventHandlingResult.AlreadyProcessed;
                }

                logger.LogError(
                    "Unexpected payment {PaymentId} of {Amount} {Currency} succeeded for order {OrderId} " +
                    "with status {OrderStatus}, payment status {PaymentStatus}, current attempt {PaymentAttemptId} " +
                    "and total {TotalAmount}. The order was not marked as paid; the payment needs manual handling.",
                    message.PaymentId,
                    message.Amount,
                    message.Currency,
                    order.Id,
                    order.Status,
                    order.PaymentStatus,
                    order.PaymentAttemptId,
                    order.TotalAmount);

                return PaymentEventHandlingResult.UnexpectedPaymentSucceeded;
            },
            cancellationToken);
    }

    public async Task<PaymentEventHandlingResult> HandleAsync(
        PaymentFailed message,
        CancellationToken cancellationToken)
    {
        if (!HasValidEnvelope(
                message.MessageId,
                message.PaymentId,
                message.OrderId,
                message.Amount,
                message.Currency,
                message.OccurredAtUtc))
        {
            return PaymentEventHandlingResult.InvalidPayload;
        }

        return await HandleInTransactionAsync(
            message.MessageId,
            nameof(PaymentFailed),
            async () =>
            {
                if (await orderRepository.TryMarkPaymentAttemptFailedAsync(
                        message.OrderId,
                        message.PaymentId,
                        cancellationToken))
                {
                    return PaymentEventHandlingResult.Processed;
                }

                var order = await dbContext.Orders
                    .AsNoTracking()
                    .SingleOrDefaultAsync(
                        order => order.Id == message.OrderId,
                        cancellationToken);

                if (order is null)
                    return PaymentEventHandlingResult.OrderNotFound;

                if (order.PaymentId == message.PaymentId)
                {
                    // The same payment is recorded as succeeded.
                    return PaymentEventHandlingResult.Conflict;
                }

                logger.LogInformation(
                    "Ignoring failure of payment {PaymentId} for order {OrderId}: " +
                    "it is not the current attempt {PaymentAttemptId} (payment status {PaymentStatus}).",
                    message.PaymentId,
                    order.Id,
                    order.PaymentAttemptId,
                    order.PaymentStatus);

                return PaymentEventHandlingResult.StaleIgnored;
            },
            cancellationToken);
    }

    private async Task<PaymentEventHandlingResult> HandleInTransactionAsync(
        Guid messageId,
        string messageType,
        Func<Task<PaymentEventHandlingResult>> apply,
        CancellationToken cancellationToken)
    {
        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);

        var existingMessage = await dbContext.InboxMessages
            .AsNoTracking()
            .SingleOrDefaultAsync(
                message => message.Id == messageId,
                cancellationToken);

        if (existingMessage is not null)
        {
            return existingMessage.Type == messageType
                ? PaymentEventHandlingResult.AlreadyProcessed
                : PaymentEventHandlingResult.Conflict;
        }

        var result = await apply();

        if (result is not (PaymentEventHandlingResult.Processed
            or PaymentEventHandlingResult.AlreadyProcessed
            or PaymentEventHandlingResult.StaleIgnored))
        {
            // Rolled back on dispose; the message goes to the dead-letter queue.
            return result;
        }

        dbContext.InboxMessages.Add(new InboxMessage
        {
            Id = messageId,
            Type = messageType,
            ProcessedAtUtc = DateTimeOffset.UtcNow
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return result;
    }

    private static bool HasValidEnvelope(
        Guid messageId,
        Guid paymentId,
        int orderId,
        decimal amount,
        string currency,
        DateTime occurredAtUtc)
    {
        return messageId != Guid.Empty &&
            paymentId != Guid.Empty &&
            orderId > 0 &&
            amount > 0 &&
            !string.IsNullOrWhiteSpace(currency) &&
            occurredAtUtc != default &&
            occurredAtUtc.Kind == DateTimeKind.Utc;
    }
}
