using System.Net;
using System.Text.Json;
using ECommerce.Application.Authorization;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Carts;

/// <summary>The cart view, ownership of cart items and validation of cart requests over HTTP.</summary>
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

    [Fact]
    public async Task Cart_ReturnsTheStoreOfEachItem()
    {
        var shop = await Host.SeedShopAsync();
        var other = await Host.SeedCatalogAsync([new("Desk Lamp", 12.50m)]);
        var shopStore = await Host.QueryAsync(db => db.Products
            .Where(product => product.Id == shop.ProductId)
            .Select(product => new { product.SellerProfile!.Id, product.SellerProfile.StoreName })
            .SingleAsync());
        var client = CreateClient(shop.CustomerId);

        var added = await client.PostAsync(
            "/api/carts/items",
            ApiClientExtensions.Json($$"""{"productId":{{other.ProductIds[0]}},"quantity":1}"""));
        Assert.True(added.IsSuccessStatusCode);

        var response = await client.GetAsync("/api/carts");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var stores = json.RootElement.GetProperty("items").EnumerateArray().ToDictionary(
            item => item.GetProperty("productId").GetInt32(),
            item => (item.GetProperty("sellerProfileId").GetInt32(), item.GetProperty("storeName").GetString()));

        Assert.Equal(2, stores.Count);
        Assert.Equal((shopStore.Id, shopStore.StoreName), stores[shop.ProductId]);
        Assert.Equal((other.SellerProfileId, other.StoreName), stores[other.ProductIds[0]]);
    }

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
