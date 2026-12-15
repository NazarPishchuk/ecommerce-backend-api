using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Cancellation of one expired order (<c>IOrderService.CancelExpiredAsync</c>),
/// with the cancellation time passed explicitly.
/// </summary>
public sealed class OrderExpirationTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private TimeSpan Grace => Host.Reservation.PaymentPendingGracePeriod;

    private async Task<DateTimeOffset> DeadlineOfAsync(int orderId) =>
        (await Host.GetOrderAsync(orderId)).ReservationExpiresAtUtc;

    [Fact]
    public async Task ExpiredUnpaidOrder_IsCancelledAndItsStockReturned()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var deadline = await DeadlineOfAsync(orderId);

        var result = await Host.CancelExpiredAsync(orderId, deadline.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(OrderPaymentStatus.Unpaid, result.Value!.PaymentStatus);
        Assert.Equal(deadline, result.Value.ReservationExpiresAtUtc);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
        Assert.All(
            await Host.GetSellerOrderStatusesAsync(orderId),
            status => Assert.Equal(SellerOrderStatus.Cancelled, status));
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task UnpaidOrder_IsCancelledExactlyAtTheDeadline_NotOneTickBefore()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var deadline = await DeadlineOfAsync(orderId);

        var early = await Host.CancelExpiredAsync(orderId, deadline.AddTicks(-1));

        Assert.Equal("Order.CancelNotAllowed", early.Error!.Code);
        Assert.Equal(OrderStatus.Pending, (await Host.GetOrderAsync(orderId)).Status);
        Assert.Equal(6, await Host.GetProductQuantityAsync(shop.ProductId));

        var atDeadline = await Host.CancelExpiredAsync(orderId, deadline);

        Assert.True(atDeadline.IsSuccess, atDeadline.Error?.Message);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task PaymentPendingOrder_WithinTheGracePeriod_IsNotCancelled()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        var deadline = await DeadlineOfAsync(orderId);

        foreach (var now in new[] { deadline, deadline + Grace / 2, deadline + Grace - TimeSpan.FromTicks(1) })
        {
            var result = await Host.CancelExpiredAsync(orderId, now);

            Assert.Equal("Order.CancelNotAllowed", result.Error!.Code);
        }

        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(attemptId, order.PaymentAttemptId);
        Assert.All(
            await Host.GetSellerOrderStatusesAsync(orderId),
            status => Assert.Equal(SellerOrderStatus.Pending, status));
        Assert.Equal(6, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task PaymentPendingOrder_AtTheEndOfTheGracePeriod_IsCancelledAndKeepsTheAttempt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        var deadline = await DeadlineOfAsync(orderId);

        var result = await Host.CancelExpiredAsync(orderId, deadline + Grace);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(OrderPaymentStatus.PaymentPending, result.Value!.PaymentStatus);
        Assert.Equal(attemptId, result.Value.PaymentAttemptId);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(attemptId, order.PaymentAttemptId);
        Assert.All(
            await Host.GetSellerOrderStatusesAsync(orderId),
            status => Assert.Equal(SellerOrderStatus.Cancelled, status));
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task PaidOrder_IsNeverCancelled()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal));

        var result = await Host.CancelExpiredAsync(orderId, DateTimeOffset.MaxValue);

        Assert.Equal("Order.CancelNotAllowed", result.Error!.Code);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(6, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task ManuallyCancelledOrder_IsNotCancelledAgain()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        Assert.True((await Host.CancelAsync(orderId, shop.CustomerId)).IsSuccess);

        var result = await Host.CancelExpiredAsync(orderId, DateTimeOffset.MaxValue);

        Assert.Equal("Order.CancelNotAllowed", result.Error!.Code);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task UnknownOrder_IsNotFound()
    {
        var result = await Host.CancelExpiredAsync(int.MaxValue, DateTimeOffset.MaxValue);

        Assert.Equal("Order.NotFound", result.Error!.Code);
    }

    [Fact]
    public async Task OrderFromTwoSellers_CancelsBothSellerOrdersAndReturnsBothStocks()
    {
        var (_, productIds, orderId) = await Host.CreateMultiSellerOrderAsync(10, 3, 5);
        var deadline = await DeadlineOfAsync(orderId);

        var result = await Host.CancelExpiredAsync(orderId, deadline);

        Assert.True(result.IsSuccess, result.Error?.Message);
        var sellerOrders = await Host.GetSellerOrderStatusesAsync(orderId);
        Assert.Equal(2, sellerOrders.Count);
        Assert.All(sellerOrders, status => Assert.Equal(SellerOrderStatus.Cancelled, status));
        Assert.Equal(10, await Host.GetProductQuantityAsync(productIds[0]));
        Assert.Equal(10, await Host.GetProductQuantityAsync(productIds[1]));
    }

    [Fact]
    public async Task RepeatedCancellation_ReturnsTheStockOnce()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var deadline = await DeadlineOfAsync(orderId);

        var first = await Host.CancelExpiredAsync(orderId, deadline);
        var second = await Host.CancelExpiredAsync(orderId, deadline.AddHours(1));

        Assert.True(first.IsSuccess);
        Assert.Equal("Order.CancelNotAllowed", second.Error!.Code);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task ParallelCancellations_OfOneOrder_SucceedOnceAndReturnTheStockOnce()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var deadline = await DeadlineOfAsync(orderId);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ =>
                Task.Run(() => Host.CancelExpiredAsync(orderId, deadline))));

        Assert.Single(results, result => result.IsSuccess);
        Assert.All(
            results.Where(result => result.IsFailure),
            result => Assert.Equal("Order.CancelNotAllowed", result.Error!.Code));
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task FailureWhileReturningStock_RollsEverythingBack_AndALaterRunCancels()
    {
        var (_, productIds, orderId) = await Host.CreateMultiSellerOrderAsync(10, 3, 5);
        var deadline = await DeadlineOfAsync(orderId);
        // Stock is returned in ascending product id order: the first
        // product is already returned when the second one fails.
        Host.StockFaults.FailStockReturnOf(productIds[1]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Host.CancelExpiredAsync(orderId, deadline));

        Assert.Equal([productIds[0]], Host.StockFaults.IncreasedProducts);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.All(
            await Host.GetSellerOrderStatusesAsync(orderId),
            status => Assert.Equal(SellerOrderStatus.Pending, status));
        Assert.Equal(7, await Host.GetProductQuantityAsync(productIds[0]));
        Assert.Equal(5, await Host.GetProductQuantityAsync(productIds[1]));

        Host.StockFaults.Reset();
        var retry = await Host.CancelExpiredAsync(orderId, deadline);

        Assert.True(retry.IsSuccess, retry.Error?.Message);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(productIds[0]));
        Assert.Equal(10, await Host.GetProductQuantityAsync(productIds[1]));
    }
}
