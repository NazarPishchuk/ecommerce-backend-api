using System.Net;
using ECommerce.Application.Authorization;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>Orders requested over HTTP by a customer who does not own them.</summary>
public sealed class OrderOwnershipTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static ApiFactory? _api;

    [Theory]
    [InlineData("GET", "")]
    [InlineData("PATCH", "/cancel")]
    public async Task OrderOfAnotherCustomer_IsNotFound_AndUnchanged(string method, string action)
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var other = await Host.SeedShopAsync();
        var api = _api ??= new ApiFactory(Host.ConnectionString);

        Task<HttpResponseMessage> SendAsync(string customerId) =>
            api.CreateClientFor(customerId, AppRoles.Customer).SendAsync(
                new HttpRequestMessage(new HttpMethod(method), $"/api/orders/{orderId}{action}"));

        await ApiClientExtensions.AssertProblemAsync(
            await SendAsync(other.CustomerId), HttpStatusCode.NotFound, "Order.NotFound");

        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal([SellerOrderStatus.Pending], await Host.GetSellerOrderStatusesAsync(orderId));
        Assert.Equal(6, await Host.GetProductQuantityAsync(shop.ProductId));

        // The same request works for the owner: only the customer was wrong.
        Assert.True((await SendAsync(shop.CustomerId)).IsSuccessStatusCode);
    }
}
