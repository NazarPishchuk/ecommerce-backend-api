using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Orders;

public sealed class SellerConfirmTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private Task<int> GetSellerOrderIdAsync(int orderId)
    {
        return Host.QueryAsync(db => db.SellerOrders
            .Where(sellerOrder => sellerOrder.OrderId == orderId)
            .Select(sellerOrder => sellerOrder.Id)
            .SingleAsync());
    }

    private Task<Result> ConfirmAsync(int sellerOrderId, string sellerId)
    {
        return Host.RunAsync<IOrderService, Result>(service =>
            service.ConfirmSellerOrderAsync(
                sellerOrderId,
                sellerId,
                CancellationToken.None));
    }

    private Task<SellerOrderStatus> GetSellerOrderStatusAsync(int sellerOrderId)
    {
        return Host.QueryAsync(db => db.SellerOrders
            .Where(sellerOrder => sellerOrder.Id == sellerOrderId)
            .Select(sellerOrder => sellerOrder.Status)
            .SingleAsync());
    }

    [Fact]
    public async Task Confirm_UnpaidOrder_IsRejected()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var sellerOrderId = await GetSellerOrderIdAsync(orderId);

        var result = await ConfirmAsync(sellerOrderId, shop.SellerId);

        Assert.Equal("SellerOrder.PaymentRequired", result.Error!.Code);
        Assert.Equal(SellerOrderStatus.Pending, await GetSellerOrderStatusAsync(sellerOrderId));
    }

    [Fact]
    public async Task Confirm_WhilePaymentPending_IsRejected()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        await Host.PayAsync(orderId, shop.CustomerId);
        var sellerOrderId = await GetSellerOrderIdAsync(orderId);

        var result = await ConfirmAsync(sellerOrderId, shop.SellerId);

        Assert.Equal("SellerOrder.PaymentRequired", result.Error!.Code);
        Assert.Equal(SellerOrderStatus.Pending, await GetSellerOrderStatusAsync(sellerOrderId));
    }

    [Fact]
    public async Task Confirm_PaidOrder_ConfirmsSellerOrder()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal));
        var sellerOrderId = await GetSellerOrderIdAsync(orderId);

        var result = await ConfirmAsync(sellerOrderId, shop.SellerId);

        Assert.True(result.IsSuccess);
        Assert.Equal(SellerOrderStatus.Confirmed, await GetSellerOrderStatusAsync(sellerOrderId));
        Assert.Equal(OrderStatus.Processing, (await Host.GetOrderAsync(orderId)).Status);
    }
}
