using System.Globalization;
using System.Net;
using System.Text.Json;
using ECommerce.Application.Authorization;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// Prices of create and update requests against the Price column
/// (decimal(18,2)): stored exactly or rejected.
/// </summary>
public sealed class ProductPriceValidationTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static ApiFactory? _api;

    private async Task<(CatalogSeed Seed, HttpResponseMessage Create, HttpResponseMessage Update)>
        SendAsync(string price)
    {
        var seed = await Host.SeedCatalogAsync([new("Existing", 5m)]);
        var client = (_api ??= new ApiFactory(Host.ConnectionString))
            .CreateClientFor(seed.SellerId, AppRoles.Seller);

        var create = await client.PostAsync(
            "/api/products",
            ApiClientExtensions.Json(
                $$"""{"name":"Created","description":"New","price":{{price}},"quantity":1,"categoryId":{{seed.CategoryId}}}"""));
        var update = await client.PutAsync(
            $"/api/products/{seed.ProductIds[0]}",
            ApiClientExtensions.Json(
                $$"""{"name":"Existing","description":"Edited","price":{{price}},"categoryId":{{seed.CategoryId}}}"""));

        return (seed, create, update);
    }

    private Task<List<decimal>> GetPricesAsync(CatalogSeed seed) =>
        Host.QueryAsync(db => db.Products
            .Where(product => product.CategoryId == seed.CategoryId)
            .Select(product => product.Price)
            .ToListAsync());

    [Theory]
    [InlineData("0")]
    [InlineData("0.009999999999999999999")] // 0.01 when compared as double
    [InlineData("10.005")]
    [InlineData("10000000000000000")]
    public async Task PriceTheColumnCannotStore_Returns400(string price)
    {
        var (seed, create, update) = await SendAsync(price);

        foreach (var response in new[] { create, update })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var field = Assert.Single(json.RootElement.GetProperty("errors").EnumerateObject().ToList());
            Assert.Equal("Price", field.Name);
        }

        Assert.Equal(5m, Assert.Single(await GetPricesAsync(seed)));
    }

    [Theory]
    [InlineData("0.01")]
    [InlineData("12.500")]
    [InlineData("9999999999999999.99")]
    public async Task PriceTheColumnCanStore_IsStoredExactly(string price)
    {
        var (seed, create, update) = await SendAsync(price);

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var expected = decimal.Parse(price, CultureInfo.InvariantCulture);
        Assert.Equal([expected, expected], await GetPricesAsync(seed));
    }
}
