using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

public sealed class CheckoutTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    [Fact]
    public async Task Checkout_CreatesUnpaidOrderWithReservationFromCheckoutTime()
    {
        var checkoutTime = Host.Clock.GetUtcNow();

        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 3);

        var order = await Host.GetOrderAsync(orderId);

        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal(checkoutTime + TimeSpan.FromMinutes(30), order.ReservationExpiresAtUtc);
        Assert.Null(order.PaymentAttemptId);
        Assert.Null(order.PaymentId);
        Assert.Null(order.PaidAtUtc);
        Assert.Equal(shop.OrderTotal, order.TotalAmount);
        Assert.Equal(7, await Host.GetProductQuantityAsync(shop.ProductId));
    }
}
