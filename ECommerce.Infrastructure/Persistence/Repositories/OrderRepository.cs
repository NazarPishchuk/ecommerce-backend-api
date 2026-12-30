using System.Linq.Expressions;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Orders.Seller;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Orders;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class OrderRepository(
    ECommerceDbContext dbContext,
    IConfigurationProvider mapperConfiguration,
    IDemoMode demoMode) : IOrderRepository
{
    public void Add(Order order)
    {
        dbContext.Orders.Add(order);
    }

    public Task<Order?> GetByIdAndUserIdAsync(int id, string userId, CancellationToken cancellationToken)
    {
        return dbContext.Orders
            .AsNoTracking()
            .Include(x => x.SellerOrders)
                .ThenInclude(x => x.OrderItems)
                    .ThenInclude(x => x.Product)
            .FirstOrDefaultAsync(
            x => x.Id == id && x.UserId == userId,
            cancellationToken);
    }

    public async Task<bool> TryStartPaymentAttemptAsync(
        int orderId,
        string userId,
        Guid paymentAttemptId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Orders
            .Where(order =>
                order.Id == orderId &&
                order.UserId == userId &&
                order.Status == OrderStatus.Pending &&
                order.PaymentStatus == OrderPaymentStatus.Unpaid &&
                order.ReservationExpiresAtUtc > now)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        order => order.PaymentStatus,
                        OrderPaymentStatus.PaymentPending)
                    .SetProperty(
                        order => order.PaymentAttemptId,
                        paymentAttemptId),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task<bool> TryMarkPaymentAttemptFailedAsync(
        int orderId,
        Guid paymentAttemptId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Orders
            .Where(order =>
                order.Id == orderId &&
                order.PaymentStatus == OrderPaymentStatus.PaymentPending &&
                order.PaymentAttemptId == paymentAttemptId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        order => order.PaymentStatus,
                        OrderPaymentStatus.Unpaid)
                    .SetProperty(
                        order => order.PaymentAttemptId,
                        (Guid?)null),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task<bool> TryMarkPaymentSucceededAsync(
        int orderId,
        Guid paymentId,
        decimal amount,
        DateTimeOffset paidAtUtc,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Orders
            .Where(order =>
                order.Id == orderId &&
                order.Status == OrderStatus.Pending &&
                order.PaymentStatus == OrderPaymentStatus.PaymentPending &&
                order.PaymentAttemptId == paymentId &&
                order.TotalAmount == amount)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        order => order.PaymentStatus,
                        OrderPaymentStatus.Paid)
                    .SetProperty(
                        order => order.PaymentId,
                        paymentId)
                    .SetProperty(
                        order => order.PaidAtUtc,
                        paidAtUtc),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task<bool> TryCancelOrderAsync(
        int orderId,
        string userId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Orders
            .Where(order =>
                order.Id == orderId &&
                order.UserId == userId &&
                order.Status == OrderStatus.Pending &&
                order.PaymentStatus == OrderPaymentStatus.Unpaid)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    order => order.Status,
                    OrderStatus.Cancelled),
                cancellationToken);

        return affectedRows == 1;
    }

    public Task<PagedResult<GetOrderListDto>> GetByUserIdAsync(
        string userId,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        return dbContext.Orders
            .AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ProjectTo<GetOrderListDto>(mapperConfiguration)
            .ToPagedResultAsync(page, cancellationToken);
    }

    /// <summary>
    /// The expiry rule shared by the page query and the conditional update:
    /// an active order that is unpaid at its deadline, or has a payment in
    /// progress at its deadline plus the grace period (passed in as
    /// <paramref name="paymentPendingCutoff"/>).
    /// </summary>
    private static Expression<Func<Order, bool>> IsExpired(
        DateTimeOffset now,
        DateTimeOffset paymentPendingCutoff)
    {
        return order =>
            order.Status == OrderStatus.Pending &&
            ((order.PaymentStatus == OrderPaymentStatus.Unpaid &&
              order.ReservationExpiresAtUtc <= now) ||
             (order.PaymentStatus == OrderPaymentStatus.PaymentPending &&
              order.ReservationExpiresAtUtc <= paymentPendingCutoff));
    }

    public async Task<IReadOnlyList<ExpiredOrderRef>> GetExpiredOrdersPageAsync(
        DateTimeOffset now,
        DateTimeOffset paymentPendingCutoff,
        ExpiredOrderRef? after,
        int take,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Orders
            .AsNoTracking()
            .Where(IsExpired(now, paymentPendingCutoff));

        if (after is not null)
        {
            var afterDeadline = after.ReservationExpiresAtUtc;
            var afterId = after.OrderId;

            query = query.Where(order =>
                order.ReservationExpiresAtUtc > afterDeadline ||
                (order.ReservationExpiresAtUtc == afterDeadline &&
                 order.Id > afterId));
        }

        return await query
            .OrderBy(order => order.ReservationExpiresAtUtc)
            .ThenBy(order => order.Id)
            .Take(take)
            .Select(order => new ExpiredOrderRef(
                order.Id,
                order.ReservationExpiresAtUtc))
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> TryCancelExpiredOrderAsync(
        int orderId,
        DateTimeOffset now,
        DateTimeOffset paymentPendingCutoff,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.Orders
            .Where(order => order.Id == orderId)
            .Where(IsExpired(now, paymentPendingCutoff))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    order => order.Status,
                    OrderStatus.Cancelled),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task<bool> TryCancelSellerOrdersAsync(
        int orderId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.SellerOrders
            .Where(x =>
                x.OrderId == orderId &&
                x.Status == SellerOrderStatus.Pending &&
                !dbContext.SellerOrders.Any(sellerOrder =>
                    sellerOrder.OrderId == orderId &&
                    sellerOrder.Status != SellerOrderStatus.Pending))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    x => x.Status,
                    SellerOrderStatus.Cancelled),
                cancellationToken);

        return affectedRows > 0;
    }

    /// <summary>Seller orders whose parent order has been paid.</summary>
    private static readonly Expression<Func<SellerOrder, bool>> IsVisibleToSeller =
        sellerOrder =>
            sellerOrder.Order.PaymentStatus == OrderPaymentStatus.Paid ||
            sellerOrder.Order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded ||
            sellerOrder.Order.PaymentStatus == OrderPaymentStatus.Refunded;

    /// <summary>
    /// The seller may still act: they own the seller order and are not
    /// banned, and the order is active and paid or partially refunded.
    /// </summary>
    private IQueryable<SellerOrder> ActionableSellerOrder(int id, string userId)
    {
        return dbContext.SellerOrders
            .Where(x =>
                x.Id == id &&
                x.SellerProfile != null &&
                x.SellerProfile.UserId == userId &&
                dbContext.Users.Any(user =>
                    user.Id == userId &&
                    !user.IsSellerBanned) &&
                x.Status == SellerOrderStatus.Pending &&
                (x.Order.PaymentStatus == OrderPaymentStatus.Paid ||
                 x.Order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded) &&
                (x.Order.Status == OrderStatus.Pending ||
                 x.Order.Status == OrderStatus.Processing));
    }

    public Task<PagedResult<GetSellerOrderListDto>> GetSellerOrdersByUserIdAsync(
        string userId,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        return dbContext.SellerOrders
            .AsNoTracking()
            .Where(x =>
                x.SellerProfile != null &&
                x.SellerProfile.UserId == userId)
            .Where(IsVisibleToSeller)
            .OrderByDescending(x => x.Order.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ProjectTo<GetSellerOrderListDto>(mapperConfiguration)
            .ToPagedResultAsync(page, cancellationToken);
    }

    public async Task<SellerOrder?> GetSellerOrderByIdAndUserIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.SellerOrders
            .AsNoTracking()
            .Include(x => x.Order)
            .Include(x => x.OrderItems)
                .ThenInclude(x => x.Product)
            .Where(IsVisibleToSeller)
            .FirstOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.SellerProfile != null &&
                    x.SellerProfile.UserId == userId,
                cancellationToken);
    }

    public async Task<Order?> LockOrderAsync(
        int orderId,
        CancellationToken cancellationToken)
    {
        var orders = await dbContext.Orders
            .FromSql($"SELECT * FROM [Orders] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {orderId}")
            .AsNoTracking()
            .TagWith(OrderQueryTags.Lock)
            .ToListAsync(cancellationToken);

        return orders.SingleOrDefault();
    }

    public async Task<bool> TryConfirmSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await ActionableSellerOrder(id, userId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    x => x.Status,
                    SellerOrderStatus.Confirmed),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task RecalculateOrderStatusAsync(
    int orderId,
    CancellationToken cancellationToken)
    {
        await dbContext.Orders
            .Where(order =>
                order.Id == orderId &&
                order.Status != OrderStatus.Cancelled)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    order => order.Status,
                    order =>
                        !dbContext.SellerOrders.Any(sellerOrder =>
                            sellerOrder.OrderId == orderId &&
                            sellerOrder.Status != SellerOrderStatus.Pending)
                                ? OrderStatus.Pending

                        : !dbContext.SellerOrders.Any(sellerOrder =>
                            sellerOrder.OrderId == orderId &&
                            sellerOrder.Status != SellerOrderStatus.Rejected)
                                ? OrderStatus.Rejected

                        : OrderStatus.Processing),
                cancellationToken);
    }

    public async Task<bool> TryRejectSellerOrderAsync(
        int id,
        string userId,
        Guid refundId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await ActionableSellerOrder(id, userId)
            .Where(x =>
                x.RefundStatus == SellerOrderRefundStatus.None &&
                x.RefundId == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.Status, SellerOrderStatus.Rejected)
                    .SetProperty(x => x.RefundId, refundId)
                    .SetProperty(x => x.RefundStatus, SellerOrderRefundStatus.Pending),
                cancellationToken);

        return affectedRows == 1;
    }

    public Task<PagedResult<GetAdminOrderListDto>> GetAllAsync(
        AdminOrderFilter filter,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Orders.AsNoTracking();

        if (filter.Status is { } status)
            query = query.Where(x => x.Status == status);

        if (filter.PaymentStatus is { } paymentStatus)
            query = query.Where(x => x.PaymentStatus == paymentStatus);

        if (filter.EmailSearch is { } search)
        {
            var orderId = filter.OrderId;
            var customers = dbContext.Users.WherePersonalDataIsSearchable(demoMode);

            query = query.Where(x =>
                x.Id == orderId ||
                customers.Any(user =>
                    user.Id == x.UserId &&
                    user.Email!.Contains(search)));
        }

        return query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ProjectTo<GetAdminOrderListDto>(mapperConfiguration)
            .ToPagedResultAsync(page, cancellationToken);
    }

    public async Task<Order?> GetByIdAsync(
        int id,
        CancellationToken cancellationToken)
    {
        return await dbContext.Orders
            .AsNoTracking()
            .Include(x => x.SellerOrders)
                .ThenInclude(x => x.OrderItems)
                    .ThenInclude(x => x.Product)
            .FirstOrDefaultAsync(
                x => x.Id == id,
                cancellationToken);
    }
}

