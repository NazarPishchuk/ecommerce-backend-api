using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Common;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Orders.Seller;
using ECommerce.Application.Orders;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IOrderService
{
    Task<Result<GetOrderDto>> CheckoutAsync(
        string userId,
        CancellationToken cancellationToken);

    Task<Result<PagedResult<GetSellerOrderListDto>>> GetMineSellerOrdersAsync(
        string userId,
        PageQuery query,
        CancellationToken cancellationToken);

    Task<Result<GetSellerOrderDetailsDto>> GetMineSellerOrderByIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task<Result<PagedResult<GetOrderListDto>>> GetMineAsync(
        string userId,
        PageQuery query,
        CancellationToken cancellationToken);

    Task<Result<GetOrderDto>> GetMineByIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task<Result> CancelAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// A page of orders whose reservation expired at <paramref name="now"/>
    /// (with a payment in progress: also the grace period), after
    /// <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<ExpiredOrderRef>> GetExpiredOrdersPageAsync(
        DateTimeOffset now,
        ExpiredOrderRef? after,
        int take,
        CancellationToken cancellationToken);

    /// <summary>
    /// Cancels the order if it is still expired at <paramref name="now"/>
    /// and returns its stock exactly once. Fails with
    /// <c>Order.CancelNotAllowed</c> if another operation changed it first.
    /// </summary>
    Task<Result<ExpiredOrderCancellation>> CancelExpiredAsync(
        int orderId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<Result> ConfirmSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    Task<Result> RejectSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// A page of all orders. Fails with a validation error if a query
    /// parameter is invalid.
    /// </summary>
    Task<Result<PagedResult<GetAdminOrderListDto>>> GetAllForAdminAsync(
        GetAdminOrdersQuery query,
        CancellationToken cancellationToken);

    Task<Result<GetAdminOrderDto>> GetByIdForAdminAsync(
        int id,
        CancellationToken cancellationToken);
}
