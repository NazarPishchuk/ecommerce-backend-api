using System.Data;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Orders;
using ECommerce.Application.Payments;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Inbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ECommerce.Infrastructure.Messaging.Refunds;

/// <summary>A final refund outcome reported by PaymentService.</summary>
public sealed record RefundOutcome(
    Guid RefundId,
    Guid PaymentId,
    int OrderId,
    decimal Amount,
    string Currency,
    bool Succeeded,
    DateTimeOffset CompletedAtUtc,
    string? FailureCode);

/// <summary>
/// Applies refund outcomes to seller orders. The refund id finds the seller
/// order; under the order row lock (the lock every seller-order transaction
/// takes first) the outcome is checked against the refund that was
/// requested, the refund status moves from Pending to the final status once,
/// and on success the order's payment status is derived from all succeeded
/// refunds. The inbox record is written in the same transaction. Stock is
/// never touched: it was returned when the seller rejected the order.
/// </summary>
public sealed class RefundEventHandler(
    ECommerceDbContext dbContext,
    IOrderRepository orderRepository,
    TimeProvider timeProvider,
    ILogger<RefundEventHandler> logger)
{
    public Task<PaymentEventHandlingResult> HandleAsync(
        RefundSucceeded message,
        CancellationToken cancellationToken)
    {
        if (!HasValidEnvelope(message.MessageId, message.RefundId, message.PaymentId, message.OrderId,
                message.Amount, message.Currency, message.CompletedAtUtc, message.OccurredAtUtc))
        {
            return Task.FromResult(PaymentEventHandlingResult.InvalidPayload);
        }

        return ApplyRefundOutcomeAsync(
            new RefundOutcome(
                message.RefundId,
                message.PaymentId,
                message.OrderId,
                message.Amount,
                message.Currency,
                Succeeded: true,
                new DateTimeOffset(message.CompletedAtUtc),
                FailureCode: null),
            message.MessageId,
            nameof(RefundSucceeded),
            cancellationToken);
    }

    public Task<PaymentEventHandlingResult> HandleAsync(
        RefundFailed message,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.FailureCode) ||
            !HasValidEnvelope(message.MessageId, message.RefundId, message.PaymentId, message.OrderId,
                message.Amount, message.Currency, message.FailedAtUtc, message.OccurredAtUtc))
        {
            return Task.FromResult(PaymentEventHandlingResult.InvalidPayload);
        }

        return ApplyRefundOutcomeAsync(
            new RefundOutcome(
                message.RefundId,
                message.PaymentId,
                message.OrderId,
                message.Amount,
                message.Currency,
                Succeeded: false,
                new DateTimeOffset(message.FailedAtUtc),
                message.FailureCode),
            message.MessageId,
            nameof(RefundFailed),
            cancellationToken);
    }

    /// <summary>
    /// Applies one outcome, idempotently by <paramref name="messageId"/>
    /// (inbox) and by refund id (state). Also usable without a message, e.g.
    /// by reconciliation with a message id derived from the refund.
    /// Processed / AlreadyProcessed / StaleIgnored are committed with the
    /// inbox record; any other result changes nothing.
    /// </summary>
    public async Task<PaymentEventHandlingResult> ApplyRefundOutcomeAsync(
        RefundOutcome outcome,
        Guid messageId,
        string messageType,
        CancellationToken cancellationToken)
    {
        var target = await dbContext.SellerOrders
            .AsNoTracking()
            .Where(sellerOrder => sellerOrder.RefundId == outcome.RefundId)
            .Select(sellerOrder => new { sellerOrder.Id, sellerOrder.OrderId })
            .SingleOrDefaultAsync(cancellationToken);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        var order = target is null
            ? null
            : await orderRepository.LockOrderAsync(target.OrderId, cancellationToken);

        var existingMessage = await dbContext.InboxMessages
            .AsNoTracking()
            .SingleOrDefaultAsync(message => message.Id == messageId, cancellationToken);

        if (existingMessage is not null)
        {
            return existingMessage.Type == messageType
                ? PaymentEventHandlingResult.AlreadyProcessed
                : PaymentEventHandlingResult.Conflict;
        }

        var result = target is null || order is null
            ? Stale(outcome)
            : await ApplyAsync(outcome, target.Id, order.Id, order.PaymentId, order.TotalAmount, cancellationToken);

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
            ProcessedAtUtc = timeProvider.GetUtcNow()
        });

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (result == PaymentEventHandlingResult.Processed && !outcome.Succeeded)
        {
            logger.LogWarning(
                "Refund {RefundId} of {Amount} {Currency} for order {OrderId} failed with {FailureCode}. " +
                "The seller order stays rejected; the refund needs manual handling.",
                outcome.RefundId,
                outcome.Amount,
                outcome.Currency,
                outcome.OrderId,
                outcome.FailureCode);
        }

        return result;
    }

    private PaymentEventHandlingResult Stale(RefundOutcome outcome)
    {
        logger.LogWarning(
            "Refund outcome for unknown refund {RefundId} (order {OrderId}, payment {PaymentId}) is ignored.",
            outcome.RefundId,
            outcome.OrderId,
            outcome.PaymentId);

        return PaymentEventHandlingResult.StaleIgnored;
    }

    private async Task<PaymentEventHandlingResult> ApplyAsync(
        RefundOutcome outcome,
        int sellerOrderId,
        int orderId,
        Guid? orderPaymentId,
        decimal orderTotal,
        CancellationToken cancellationToken)
    {
        // Read under the order lock: no other transaction changes it now.
        var sellerOrder = await dbContext.SellerOrders
            .AsNoTracking()
            .Where(sellerOrder => sellerOrder.Id == sellerOrderId)
            .Select(sellerOrder => new
            {
                sellerOrder.RefundId,
                sellerOrder.RefundStatus,
                sellerOrder.RefundedAtUtc,
                Amount = sellerOrder.OrderItems.Sum(item => item.UnitPrice * item.Quantity)
            })
            .SingleAsync(cancellationToken);

        if (outcome.OrderId != orderId ||
            outcome.PaymentId != orderPaymentId ||
            outcome.Amount != sellerOrder.Amount ||
            !string.Equals(outcome.Currency, PaymentDefaults.Currency, StringComparison.Ordinal))
        {
            logger.LogError(
                "Refund outcome {RefundId} ({Amount} {Currency}, order {OrderId}, payment {PaymentId}) does not match " +
                "the requested refund of seller order {SellerOrderId} ({ExpectedAmount} EUR, order {ExpectedOrderId}, " +
                "payment {ExpectedPaymentId}). Not applied.",
                outcome.RefundId,
                outcome.Amount,
                outcome.Currency,
                outcome.OrderId,
                outcome.PaymentId,
                sellerOrderId,
                sellerOrder.Amount,
                orderId,
                orderPaymentId);

            return PaymentEventHandlingResult.Conflict;
        }

        var target = outcome.Succeeded
            ? SellerOrderRefundStatus.Succeeded
            : SellerOrderRefundStatus.Failed;

        if (sellerOrder.RefundStatus == target)
            return PaymentEventHandlingResult.AlreadyProcessed;

        if (!RefundRules.CanTransition(sellerOrder.RefundStatus, target))
        {
            logger.LogError(
                "Refund {RefundId} of seller order {SellerOrderId} is already {StoredStatus}; " +
                "PaymentService now reports {ReportedStatus}. The stored outcome is kept.",
                outcome.RefundId,
                sellerOrderId,
                sellerOrder.RefundStatus,
                target);

            return PaymentEventHandlingResult.Conflict;
        }

        DateTimeOffset? refundedAtUtc = outcome.Succeeded ? outcome.CompletedAtUtc : null;

        var affectedRows = await dbContext.SellerOrders
            .Where(sellerOrder =>
                sellerOrder.Id == sellerOrderId &&
                sellerOrder.RefundId == outcome.RefundId &&
                sellerOrder.Status == SellerOrderStatus.Rejected &&
                sellerOrder.RefundStatus == SellerOrderRefundStatus.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(sellerOrder => sellerOrder.RefundStatus, target)
                    .SetProperty(sellerOrder => sellerOrder.RefundedAtUtc, refundedAtUtc),
                cancellationToken);

        if (affectedRows != 1)
            return PaymentEventHandlingResult.Conflict;

        if (outcome.Succeeded)
            await RecalculatePaymentStatusAsync(orderId, orderTotal, cancellationToken);

        return PaymentEventHandlingResult.Processed;
    }

    /// <summary>
    /// Derives the payment status from the succeeded refunds of all seller
    /// orders (never from pending or failed ones). PaymentId, PaidAtUtc and
    /// the total are kept.
    /// </summary>
    private async Task RecalculatePaymentStatusAsync(
        int orderId,
        decimal orderTotal,
        CancellationToken cancellationToken)
    {
        var refunded = await dbContext.SellerOrders
            .Where(sellerOrder =>
                sellerOrder.OrderId == orderId &&
                sellerOrder.RefundStatus == SellerOrderRefundStatus.Succeeded)
            .SelectMany(sellerOrder => sellerOrder.OrderItems)
            .SumAsync(item => (decimal?)(item.UnitPrice * item.Quantity), cancellationToken)
            ?? 0m;

        // Throws if more than the paid amount was refunded: rolled back, dead-lettered.
        var paymentStatus = RefundRules.PaymentStatusFor(orderTotal, refunded);

        var affectedRows = await dbContext.Orders
            .Where(order =>
                order.Id == orderId &&
                (order.PaymentStatus == OrderPaymentStatus.Paid ||
                 order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded ||
                 order.PaymentStatus == OrderPaymentStatus.Refunded))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(order => order.PaymentStatus, paymentStatus),
                cancellationToken);

        if (affectedRows != 1)
        {
            throw new InvalidOperationException(
                $"Order {orderId} has a succeeded refund but is not in a paid state.");
        }
    }

    private static bool HasValidEnvelope(
        Guid messageId,
        Guid refundId,
        Guid paymentId,
        int orderId,
        decimal amount,
        string currency,
        DateTime completedAtUtc,
        DateTime occurredAtUtc)
    {
        return messageId != Guid.Empty &&
            refundId != Guid.Empty &&
            paymentId != Guid.Empty &&
            orderId > 0 &&
            amount > 0 &&
            !string.IsNullOrWhiteSpace(currency) &&
            completedAtUtc != default &&
            completedAtUtc.Kind == DateTimeKind.Utc &&
            occurredAtUtc != default &&
            occurredAtUtc.Kind == DateTimeKind.Utc;
    }
}
