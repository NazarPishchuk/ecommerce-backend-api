using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Common;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Orders.Seller;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Sellers see a seller order only once its order has been paid: paid,
/// partially refunded and refunded orders (rejected history included) are
/// listed; unpaid orders and orders with a payment in progress are not
/// found anywhere, and cannot be confirmed or rejected.
/// </summary>
public sealed class SellerOrderVisibilityTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private Task<IReadOnlyList<GetSellerOrderListDto>> ListAsync(string sellerId) =>
        Host.RunAsync<IOrderService, IReadOnlyList<GetSellerOrderListDto>>(async service =>
            (await service.GetMineSellerOrdersAsync(
                sellerId,
                new PageQuery { PageSize = PageRequest.MaxPageSize },
                CancellationToken.None)).Value!.Items);

    private Task<Result<GetSellerOrderDetailsDto>> DetailsAsync(int id, string sellerId) =>
        Host.RunAsync<IOrderService, Result<GetSellerOrderDetailsDto>>(service =>
            service.GetMineSellerOrderByIdAsync(id, sellerId, CancellationToken.None));

    private Task<int> SellerOrderIdAsync(int orderId) =>
        Host.QueryAsync(db => db.SellerOrders
            .Where(sellerOrder => sellerOrder.OrderId == orderId)
            .Select(sellerOrder => sellerOrder.Id)
            .SingleAsync());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpaidOrPaymentPendingOrder_IsNotFoundAnywhere(bool paymentStarted)
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        if (paymentStarted)
            await Host.PayAsync(orderId, shop.CustomerId);
        var sellerOrderId = await SellerOrderIdAsync(orderId);

        Assert.DoesNotContain(await ListAsync(shop.SellerId), sellerOrder => sellerOrder.Id == sellerOrderId);
        Assert.Equal("SellerOrder.NotFound", (await DetailsAsync(sellerOrderId, shop.SellerId)).Error!.Code);
        Assert.Equal("SellerOrder.NotFound", (await Host.ConfirmAsync(sellerOrderId, shop.SellerId)).Error!.Code);
        Assert.Equal("SellerOrder.NotFound", (await Host.RejectAsync(sellerOrderId, shop.SellerId)).Error!.Code);

        var stored = await Host.GetSellerOrderAsync(sellerOrderId);
        Assert.Equal(SellerOrderStatus.Pending, stored.Status);
        Assert.Null(stored.RefundId);
        Assert.Equal(10 - 2, await Host.GetProductQuantityAsync(shop.ProductId));
        Assert.Empty(await Host.GetRefundRequestsAsync(orderId));
    }

    [Theory]
    [InlineData(OrderPaymentStatus.Paid)]
    [InlineData(OrderPaymentStatus.PartiallyRefunded)]
    [InlineData(OrderPaymentStatus.Refunded)]
    public async Task PaidOrder_IsVisible_WithItsRefundState(OrderPaymentStatus status)
    {
        var order = await Host.CreatePaidOrderAsync(10, 4, 6);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);
        await Host.RejectAsync(a.Id, a.SellerId);
        await Host.QueryAsync(db => db.Orders
            .Where(o => o.Id == order.OrderId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.PaymentStatus, status)));

        var listed = Assert.Single(await ListAsync(a.SellerId), sellerOrder => sellerOrder.Id == a.Id);
        Assert.Equal(SellerOrderStatus.Rejected, listed.Status);
        Assert.Equal(SellerOrderRefundStatus.Pending, listed.RefundStatus);
        Assert.Null(listed.RefundedAtUtc);
        Assert.Equal(status, listed.OrderPaymentStatus);

        var details = await DetailsAsync(a.Id, a.SellerId);
        Assert.True(details.IsSuccess);
        Assert.Equal(SellerOrderRefundStatus.Pending, details.Value!.RefundStatus);
        Assert.Equal(40m, details.Value.TotalAmount);

        Assert.Single(await ListAsync(b.SellerId), sellerOrder => sellerOrder.Id == b.Id);
    }

    [Fact]
    public async Task CustomerOrderView_ShowsTheRefundOfEachSellerOrder()
    {
        var order = await Host.CreatePaidOrderAsync(10, 4, 6);
        var a = order.SellerOrders[0];
        await Host.RejectAsync(a.Id, a.SellerId);
        var refundId = (await Host.GetSellerOrderAsync(a.Id)).RefundId;

        var view = await Host.RunAsync<IOrderService, ECommerce.Application.DTOs.Orders.Customer.GetOrderDto>(async service =>
            (await service.GetMineByIdAsync(order.OrderId, order.CustomerId, CancellationToken.None)).Value!);

        var rejected = Assert.Single(view.SellerOrders, sellerOrder => sellerOrder.Id == a.Id);
        Assert.Equal(SellerOrderRefundStatus.Pending, rejected.RefundStatus);
        Assert.Equal(refundId, rejected.RefundId);
        Assert.Single(view.SellerOrders, sellerOrder => sellerOrder.RefundStatus == SellerOrderRefundStatus.None);
    }

    [Fact]
    public async Task OrderDetails_ShowTheCurrentProductImage_ToCustomerSellerAndAdmin()
    {
        const string imageUrl = "/images/products/headphones.webp";

        var order = await Host.CreatePaidOrderAsync(10, 4);
        var sellerOrder = Assert.Single(order.SellerOrders);

        // Set after checkout: the image is the current one, not a snapshot.
        await Host.QueryAsync(db => db.Products
            .Where(product => product.Id == sellerOrder.ProductId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(product => product.ImageUrl, imageUrl)));

        var customer = await Host.RunAsync<IOrderService, Result<GetOrderDto>>(service =>
            service.GetMineByIdAsync(order.OrderId, order.CustomerId, CancellationToken.None));
        var seller = await DetailsAsync(sellerOrder.Id, sellerOrder.SellerId);
        var admin = await Host.RunAsync<IOrderService, Result<GetAdminOrderDto>>(service =>
            service.GetByIdForAdminAsync(order.OrderId, CancellationToken.None));

        Assert.Equal(imageUrl, Assert.Single(Assert.Single(customer.Value!.SellerOrders).OrderItems).ImageUrl);
        Assert.Equal(imageUrl, Assert.Single(seller.Value!.OrderItems).ImageUrl);
        Assert.Equal(imageUrl, Assert.Single(Assert.Single(admin.Value!.SellerOrders).OrderItems).ImageUrl);
    }
}
