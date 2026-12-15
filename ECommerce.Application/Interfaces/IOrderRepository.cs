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
    /// the current attempt of an active order. The reservation expiry is not
    /// checked: a terminal failure always releases the attempt.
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

    Task<bool> TryCancelSellerOrdersAsync(
        int orderId,
        string userId,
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
