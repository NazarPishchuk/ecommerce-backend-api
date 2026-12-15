using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

public sealed class OrderCancelTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private Task<Result> CancelAsync(int orderId, string userId)
    {
        return Host.RunAsync<IOrderService, Result>(service =>
            service.CancelAsync(orderId, userId, CancellationToken.None));
    }

    [Fact]
    public async Task Cancel_UnpaidOrder_CancelsAndRestoresStock()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);

        var result = await CancelAsync(orderId, shop.CustomerId);

        Assert.True(result.IsSuccess);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
        var sellerOrderStatuses = await Host.QueryAsync(db => Task.FromResult(
            db.SellerOrders.Where(s => s.OrderId == orderId).Select(s => s.Status).ToList()));
        Assert.All(sellerOrderStatuses, status => Assert.Equal(SellerOrderStatus.Cancelled, status));
    }

    [Fact]
    public async Task Cancel_Repeated_RestoresStockOnce()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        await CancelAsync(orderId, shop.CustomerId);

        var second = await CancelAsync(orderId, shop.CustomerId);

        Assert.Equal("Order.CancelNotAllowed", second.Error!.Code);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task Cancel_Concurrent_RestoresStockExactlyOnce()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ =>
                Task.Run(() => CancelAsync(orderId, shop.CustomerId))));

        Assert.Single(results, result => result.IsSuccess);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task Cancel_WhilePaymentPending_IsRejected()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        await Host.PayAsync(orderId, shop.CustomerId);

        var result = await CancelAsync(orderId, shop.CustomerId);

        Assert.Equal("Order.CancelNotAllowed", result.Error!.Code);
        Assert.Equal(ErrorType.Conflict, result.Error.Type);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(6, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task Cancel_PaidOrder_IsRejected()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal));

        var result = await CancelAsync(orderId, shop.CustomerId);

        Assert.Equal("Order.CancelNotAllowed", result.Error!.Code);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(6, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task CancelAndPay_Concurrent_NeverBothChangeTheOrder()
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
            Gateway.Reset();

            var cancelTask = Task.Run(() => CancelAsync(orderId, shop.CustomerId));
            var payTask = Task.Run(() => Host.PayAsync(orderId, shop.CustomerId));

            var cancel = await cancelTask;
            var pay = await payTask;

            Assert.True(
                cancel.IsSuccess ^ pay.IsSuccess,
                $"Iteration {iteration}: cancel {cancel.IsSuccess}, pay {pay.IsSuccess}.");

            var order = await Host.GetOrderAsync(orderId);
            var stock = await Host.GetProductQuantityAsync(shop.ProductId);
            var gatewayCalls = Gateway.Requests.Count(r => r.OrderId == orderId);

            if (cancel.IsSuccess)
            {
                Assert.Equal(OrderStatus.Cancelled, order.Status);
                Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
                Assert.Null(order.PaymentAttemptId);
                Assert.Equal(10, stock);
                Assert.Equal(0, gatewayCalls);
            }
            else
            {
                Assert.Equal(OrderStatus.Pending, order.Status);
                Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
                Assert.Equal(6, stock);
                Assert.Equal(1, gatewayCalls);
            }
        }
    }
}
