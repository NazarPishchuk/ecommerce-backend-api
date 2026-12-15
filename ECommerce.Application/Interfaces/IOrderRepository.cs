using ECommerce.Application.Orders;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Interfaces;

public interface IOrderRepository
{
    void Add(Order order);

    Task<IReadOnlyList<Order>> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken);

    Task<Order?> GetByIdAndUserIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Unpaid → PaymentPending with <paramref name="paymentAttemptId"/>, if the
    /// order belongs to the user, is active and its reservation has not
    /// expired at <paramref name="now"/>.
    /// </summary>
    Task<bool> TryStartPaymentAttemptAsync(
        int orderId,
        string userId,
        Guid paymentAttemptId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// PaymentPending → Unpaid, only if <paramref name="paymentAttemptId"/> is
    /// the current attempt. The order status and the reservation expiry are
    /// not checked: a terminal failure always releases the attempt, also of
    /// an order that was cancelled while the attempt was in progress.
    /// </summary>
    Task<bool> TryMarkPaymentAttemptFailedAsync(
        int orderId,
        Guid paymentAttemptId,
        CancellationToken cancellationToken);

    /// <summary>
    /// PaymentPending → Paid, only if <paramref name="paymentId"/> is the
    /// current attempt of an active order and <paramref name="amount"/>
    /// matches its total.
    /// </summary>
    Task<bool> TryMarkPaymentSucceededAsync(
        int orderId,
        Guid paymentId,
        decimal amount,
        DateTimeOffset paidAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets an active, unpaid order of the user to Cancelled.
    /// </summary>
    Task<bool> TryCancelOrderAsync(
        int orderId,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Pending, unpaid orders whose reservation expired at
    /// <paramref name="now"/>; with a payment in progress, only those that
    /// expired at <paramref name="paymentPendingCutoff"/>. Ordered by
    /// deadline and id, starting after <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<ExpiredOrderRef>> GetExpiredOrdersPageAsync(
        DateTimeOffset now,
        DateTimeOffset paymentPendingCutoff,
        ExpiredOrderRef? after,
        int take,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets the order to Cancelled if it is expired by the same rule as
    /// <see cref="GetExpiredOrdersPageAsync"/>. The payment status and the
    /// current attempt are kept.
    /// </summary>
    Task<bool> TryCancelExpiredOrderAsync(
        int orderId,
        DateTimeOffset now,
        DateTimeOffset paymentPendingCutoff,
        CancellationToken cancellationToken);

    /// <summary>
    /// Cancels all seller orders of the order if all are still pending.
    /// Called in the transaction that has just cancelled the order itself.
    /// </summary>
    Task<bool> TryCancelSellerOrdersAsync(
        int orderId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SellerOrder>> GetSellerOrdersByUserIdAsync(
        string userId,
        CancellationToken cancellationToken);

    Task<SellerOrder?> GetSellerOrderByIdAndUserIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task<bool> TryConfirmSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task<bool> TryRejectSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task RecalculateOrderStatusAsync(
        int orderId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<Order>> GetAllAsync(
        CancellationToken cancellationToken);

    Task<Order?> GetByIdAsync(
        int id,
        CancellationToken cancellationToken);
}
