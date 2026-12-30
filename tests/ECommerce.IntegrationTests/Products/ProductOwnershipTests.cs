using System.Net;
using ECommerce.Application.Authorization;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// Products managed over HTTP by a seller who does not own them, or by
/// their owner after an admin blocked them.
/// </summary>
public sealed class ProductOwnershipTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static ApiFactory? _api;

    private ApiFactory Api => _api ??= new ApiFactory(Host.ConnectionString);

    /// <summary>Every stored field a request could change.</summary>
    private sealed record State(
        string Name,
        string Description,
        decimal Price,
        int Quantity,
        int CategoryId,
        int? SellerProfileId,
        bool IsActive,
        bool IsBlocked);

    private Task<State> GetStateAsync(int productId) =>
        Host.QueryAsync(db => db.Products
            .Where(product => product.Id == productId)
            .Select(product => new State(
                product.Name,
                product.Description,
                product.Price,
                product.Quantity,
                product.CategoryId,
                product.SellerProfileId,
                product.IsActive,
                product.IsBlocked))
            .SingleAsync());

    private static StringContent Edit(int categoryId, string extraFields = "") =>
        ApiClientExtensions.Json(
            $$"""{"name":"Renamed","description":"Edited","price":20,"categoryId":{{categoryId}}{{extraFields}}}""");

    [Theory]
    [InlineData("GET", "/mine", true)]
    [InlineData("PUT", "", true)]
    [InlineData("PATCH", "/activate", false)]
    [InlineData("PATCH", "/deactivate", true)]
    public async Task ProductOfAnotherSeller_IsNotFound_AndUnchanged(
        string method,
        string action,
        bool isActive)
    {
        var owner = await Host.SeedCatalogAsync([new("Lamp", 12.50m, IsActive: isActive)]);
        var other = await Host.SeedCatalogAsync([]);
        var productId = owner.ProductIds[0];
        var before = await GetStateAsync(productId);

        var request = new HttpRequestMessage(new HttpMethod(method), $"/api/products/{productId}{action}");

        if (method == "PUT")
            request.Content = Edit(owner.CategoryId);

        var response = await Api.CreateClientFor(other.SellerId, AppRoles.Seller).SendAsync(request);

        await ApiClientExtensions.AssertProblemAsync(
            response, HttpStatusCode.NotFound, "Product.NotFound");
        Assert.Equal(before, await GetStateAsync(productId));
    }

    [Fact]
    public async Task BlockedProduct_StaysBlocked_WhateverItsSellerDoes()
    {
        var seed = await Host.SeedCatalogAsync([new("Lamp", 12.50m)]);
        var url = $"/api/products/{seed.ProductIds[0]}";
        var seller = Api.CreateClientFor(seed.SellerId, AppRoles.Seller);

        // Any existing user works: the Admin role comes from the token.
        var block = await Api.CreateClientFor(seed.SellerId, AppRoles.Admin)
            .PatchAsync($"{url}/block", content: null);
        Assert.Equal(HttpStatusCode.NoContent, block.StatusCode);
        var blocked = await GetStateAsync(seed.ProductIds[0]);
        Assert.True(blocked.IsBlocked);

        await ApiClientExtensions.AssertProblemAsync(
            await seller.PatchAsync($"{url}/activate", content: null),
            HttpStatusCode.Forbidden,
            "Product.Blocked");

        var bypass = await seller.PutAsync(url, Edit(seed.CategoryId, ""","isBlocked":false"""));
        Assert.Equal(HttpStatusCode.BadRequest, bypass.StatusCode);
        Assert.Equal(blocked, await GetStateAsync(seed.ProductIds[0]));

        var edit = await seller.PutAsync(url, Edit(seed.CategoryId));
        Assert.Equal(HttpStatusCode.NoContent, edit.StatusCode);
        Assert.Equal(
            blocked with { Name = "Renamed", Description = "Edited", Price = 20m },
            await GetStateAsync(seed.ProductIds[0]));

        await ApiClientExtensions.AssertProblemAsync(
            await Api.CreateClient().GetAsync(url),
            HttpStatusCode.NotFound,
            "Product.NotFound");
    }
}
