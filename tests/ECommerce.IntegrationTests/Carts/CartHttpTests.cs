using System.Net;
using ECommerce.Application.Authorization;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Carts;

/// <summary>Ownership of cart items and validation of cart requests over HTTP.</summary>
public sealed class CartHttpTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static ApiFactory? _api;

    private HttpClient CreateClient(string customerId) =>
        (_api ??= new ApiFactory(Host.ConnectionString))
            .CreateClientFor(customerId, AppRoles.Customer);

    private Task<(int Id, int Quantity)> GetItemAsync(ShopFixture shop) =>
        Host.QueryAsync(async db =>
        {
            var item = await db.CartItems
                .AsNoTracking()
                .SingleAsync(item => item.Cart.UserId == shop.CustomerId);

            return (item.Id, item.Quantity);
        });

    [Theory]
    [InlineData("PATCH", "/increment")]
    [InlineData("PATCH", "/decrement")]
    [InlineData("DELETE", "")]
    public async Task ItemOfAnotherCustomer_IsNotFound_AndUnchanged(string method, string action)
    {
        var owner = await Host.SeedShopAsync(stock: 10, cartQuantity: 2);
        var other = await Host.SeedShopAsync();
        var item = await GetItemAsync(owner);

        var response = await CreateClient(other.CustomerId).SendAsync(
            new HttpRequestMessage(new HttpMethod(method), $"/api/carts/items/{item.Id}{action}"));

        await ApiClientExtensions.AssertProblemAsync(
            response, HttpStatusCode.NotFound, "CartItem.NotFound");
        Assert.Equal(item, await GetItemAsync(owner));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Add_WithoutAPositiveQuantity_Returns400_AndChangesNothing(int quantity)
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 2);
        var item = await GetItemAsync(shop);

        var response = await CreateClient(shop.CustomerId).PostAsync(
            "/api/carts/items",
            ApiClientExtensions.Json(
                $$"""{"productId":{{shop.ProductId}},"quantity":{{quantity}}}"""));

        await ApiClientExtensions.AssertInvalidFieldAsync(response, "Quantity");
        Assert.Equal(item, await GetItemAsync(shop));
    }
}
