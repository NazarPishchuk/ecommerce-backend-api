using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Orders.Seller;
using ECommerce.Application.Orders;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Interfaces;

public interface IOrderRepository
{
    void Add(Order order);

    /// <summary>A page of the user's orders, newest first.</summary>
    Task<PagedResult<GetOrderListDto>> GetByUserIdAsync(
        string userId,
        PageRequest page,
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

    /// <summary>
    /// A page of the seller's seller orders whose parent order has been paid
    /// (paid, partially refunded or refunded), newest order first. Unpaid
    /// orders are not visible.
    /// </summary>
    Task<PagedResult<GetSellerOrderListDto>> GetSellerOrdersByUserIdAsync(
        string userId,
        PageRequest page,
        CancellationToken cancellationToken);

    /// <summary>
    /// A seller order of the seller, only if its parent order has been paid
    /// (same visibility as <see cref="GetSellerOrdersByUserIdAsync"/>).
    /// </summary>
    Task<SellerOrder?> GetSellerOrderByIdAndUserIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads the order with an update lock held until the transaction ends.
    /// Every transaction that changes a seller order of the order, or the
    /// order's payment status after payment, takes this lock first, so they
    /// run one after another and always lock in the same order.
    /// </summary>
    Task<Order?> LockOrderAsync(
        int orderId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Pending → Confirmed, if the seller owns it, is not banned and the
    /// order is active and paid (or partially refunded).
    /// </summary>
    Task<bool> TryConfirmSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Pending → Rejected with a pending refund <paramref name="refundId"/>,
    /// under the same conditions as a confirmation, and only if no refund
    /// was requested for it yet.
    /// </summary>
    Task<bool> TryRejectSellerOrderAsync(
        int id,
        string userId,
        Guid refundId,
        CancellationToken cancellationToken);

    Task RecalculateOrderStatusAsync(
        int orderId,
        CancellationToken cancellationToken);

    /// <summary>
    /// A page of all orders, newest first. The items carry no customer email
    /// or names: those come from <see cref="IAdminUserDataReader"/>.
    /// </summary>
    Task<PagedResult<GetAdminOrderListDto>> GetAllAsync(
        AdminOrderFilter filter,
        PageRequest page,
        CancellationToken cancellationToken);

    Task<Order?> GetByIdAsync(
        int id,
        CancellationToken cancellationToken);
}
