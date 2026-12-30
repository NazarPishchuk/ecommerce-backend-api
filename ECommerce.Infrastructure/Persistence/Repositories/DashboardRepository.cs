using ECommerce.Application.Dashboard;
using ECommerce.Application.DTOs.Dashboard;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Products;
using ECommerce.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class DashboardRepository(ECommerceDbContext dbContext) : IDashboardRepository
{
    public async Task<IReadOnlyList<DailySales>> GetDailySalesAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        // PaidAtUtc is set exactly for the paid states, refunded ones included.
        // DATEDIFF counts the day boundaries of datetimeoffset values in UTC.
        var days = await dbContext.Orders
            .Where(order => order.PaidAtUtc >= from && order.PaidAtUtc < to)
            .GroupBy(order => EF.Functions.DateDiffDay(from, order.PaidAtUtc!.Value))
            .Select(day => new
            {
                Offset = day.Key,
                Revenue = day.Sum(order => order.TotalAmount),
                PaidOrders = day.Count()
            })
            .ToListAsync(cancellationToken);

        var firstDay = DateOnly.FromDateTime(from.UtcDateTime);

        return days
            .Select(day => new DailySales(
                firstDay.AddDays(day.Offset),
                day.Revenue,
                day.PaidOrders))
            .ToList();
    }

    public async Task<decimal> GetRefundedAmountAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var amount = await dbContext.OrderItems
            .Where(item =>
                item.SellerOrder.RefundStatus == SellerOrderRefundStatus.Succeeded &&
                item.SellerOrder.RefundedAtUtc >= from &&
                item.SellerOrder.RefundedAtUtc < to)
            .SumAsync(item => item.UnitPrice * item.Quantity, cancellationToken);

        // SQL Server returns the product with four decimals (20.0000). Prices
        // have two, so this only drops zeros.
        return decimal.Round(amount, 2);
    }

    public async Task<DashboardCurrentStateDto> GetCurrentStateAsync(
        CancellationToken cancellationToken)
    {
        Task<int> CountProductsAsync(AdminProductStatus status) =>
            dbContext.Products.CountAsync(ProductStatusExpressions.Has(status), cancellationToken);

        Task<int> CountRefundsAsync(SellerOrderRefundStatus status) =>
            dbContext.SellerOrders.CountAsync(
                sellerOrder => sellerOrder.RefundStatus == status,
                cancellationToken);

        return new DashboardCurrentStateDto(
            new ProductStatusCountsDto(
                await CountProductsAsync(AdminProductStatus.Active),
                await CountProductsAsync(AdminProductStatus.Inactive),
                await CountProductsAsync(AdminProductStatus.Blocked)),
            await dbContext.Products.CountAsync(
                product => product.Quantity == 0,
                cancellationToken),
            await dbContext.SellerProfiles.CountAsync(cancellationToken),
            await dbContext.Users.CountAsync(
                user => user.IsSellerBanned,
                cancellationToken),
            // The states in which a seller can confirm (see OrderRepository),
            // but also of banned sellers: these orders are waiting as well.
            await dbContext.SellerOrders.CountAsync(
                sellerOrder =>
                    sellerOrder.Status == SellerOrderStatus.Pending &&
                    (sellerOrder.Order.PaymentStatus == OrderPaymentStatus.Paid ||
                     sellerOrder.Order.PaymentStatus == OrderPaymentStatus.PartiallyRefunded) &&
                    (sellerOrder.Order.Status == OrderStatus.Pending ||
                     sellerOrder.Order.Status == OrderStatus.Processing),
                cancellationToken),
            await CountRefundsAsync(SellerOrderRefundStatus.Pending),
            await CountRefundsAsync(SellerOrderRefundStatus.Failed));
    }
}
