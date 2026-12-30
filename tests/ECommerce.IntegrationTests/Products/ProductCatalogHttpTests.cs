using System.Net;
using System.Text.Json;
using ECommerce.Application.Authorization;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// GET /api/products through the real Api pipeline: query binding, the
/// JSON shape of the page and 400 for every invalid parameter.
/// </summary>
public sealed class ProductCatalogHttpTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static ApiFactory? _api;

    private HttpClient CreateClient() =>
        (_api ??= new ApiFactory(Host.ConnectionString)).CreateClient();

    [Fact]
    public async Task Catalog_ReturnsAPageWithDefaults()
    {
        var seed = await Host.SeedCatalogAsync([new("Desk Lamp", 12.50m, Quantity: 3)]);

        var response = await CreateClient().GetAsync($"/api/products?categoryId={seed.CategoryId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.Equal(1, root.GetProperty("page").GetInt32());
        Assert.Equal(20, root.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, root.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, root.GetProperty("totalPages").GetInt32());

        var item = Assert.Single(root.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(seed.ProductIds[0], item.GetProperty("id").GetInt32());
        Assert.Equal("Desk Lamp", item.GetProperty("name").GetString());
        Assert.Equal(12.50m, item.GetProperty("price").GetDecimal());
        Assert.Equal("LowStock", item.GetProperty("stockStatus").GetString());
        Assert.Equal(seed.CategoryName, item.GetProperty("categoryName").GetString());
        Assert.Equal(seed.StoreName, item.GetProperty("storeName").GetString());
    }

    /// <summary>
    /// Query string and the expected error code; null for values that do
    /// not bind, which MVC rejects with a validation problem for the field.
    /// </summary>
    public static TheoryData<string, string?> InvalidQueries() => new()
    {
        { "page=0", "Pagination.InvalidPage" },
        { "page=-1", "Pagination.InvalidPage" },
        { "pageSize=0", "Pagination.InvalidPageSize" },
        { "pageSize=101", "Pagination.InvalidPageSize" },
        { "page=2147483647&pageSize=100", "Pagination.OffsetTooLarge" },
        { "minPrice=-0.01", "Products.InvalidPrice" },
        { "maxPrice=10000000000000000", "Products.InvalidPrice" },
        { "minPrice=10&maxPrice=9.99", "Products.InvalidPriceRange" },
        { "categoryId=0", "Products.InvalidCategoryId" },
        { "sellerProfileId=0", "Products.InvalidSellerProfileId" },
        { "sellerProfileId=-1", "Products.InvalidSellerProfileId" },
        { "sort=cheapest", "Products.InvalidSort" },
        { "sort=1", "Products.InvalidSort" },
        { "search=" + new string('a', 201), "Products.InvalidSearch" },
        { "page=abc", null },
        { "inStock=maybe", null }
    };

    [Theory]
    [MemberData(nameof(InvalidQueries))]
    public async Task InvalidQuery_Returns400(string query, string? code)
    {
        var response = await CreateClient().GetAsync($"/api/products?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("traceId").GetString()));

        if (code is null)
        {
            var field = Assert.Single(json.RootElement.GetProperty("errors").EnumerateObject().ToList());
            Assert.Equal(query.Split('=')[0], field.Name, ignoreCase: true);
            Assert.NotEmpty(field.Value.EnumerateArray().ToList());
        }
        else
            Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
    }

    /// <summary>
    /// One product per case the public catalog hides, plus a visible one,
    /// in one category. Returns the category and the ids by case.
    /// </summary>
    private async Task<(CatalogSeed Seed, Dictionary<string, int> Ids)> SeedHiddenProductsAsync()
    {
        // The blocked product is still active: blocking does not change that.
        var seed = await Host.SeedCatalogAsync(
        [
            new("Visible", 10m),
            new("Inactive", 10m, IsActive: false),
            new("Blocked", 10m, IsBlocked: true),
            new("Detached", 10m, IsActive: false)
        ]);
        var banned = await Host.SeedCatalogAsync([new("Banned", 10m)], seed.CategoryId);

        await Host.SetSellerBannedAsync(banned.SellerId, banned: true);
        await Host.QueryAsync(db => db.Products
            .Where(product => product.Id == seed.ProductIds[3])
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                product => product.SellerProfileId,
                (int?)null)));

        return (seed, new Dictionary<string, int>
        {
            ["visible"] = seed.ProductIds[0],
            ["inactive"] = seed.ProductIds[1],
            ["blocked"] = seed.ProductIds[2],
            ["detached"] = seed.ProductIds[3],
            ["banned"] = banned.ProductIds[0]
        });
    }

    private async Task<List<JsonElement>> GetAdminItemsAsync(HttpClient admin, string query)
    {
        var response = await admin.GetAsync($"/api/admin/products?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return json.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.Clone())
            .ToList();
    }

    private HttpClient CreateAdminClient(string userId)
    {
        CreateClient().Dispose();
        return _api!.CreateClientFor(userId, AppRoles.Admin);
    }

    [Fact]
    public async Task AdminList_ContainsHiddenProducts_NewestFirst()
    {
        var (seed, ids) = await SeedHiddenProductsAsync();

        var items = await GetAdminItemsAsync(
            CreateAdminClient(seed.SellerId),
            $"categoryId={seed.CategoryId}");

        Assert.Equal(
            ids.Values.OrderDescending(),
            items.Select(item => item.GetProperty("id").GetInt32()));

        JsonElement Item(string name) =>
            items.Single(item => item.GetProperty("id").GetInt32() == ids[name]);

        Assert.False(Item("inactive").GetProperty("isActive").GetBoolean());
        Assert.True(Item("blocked").GetProperty("isBlocked").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Item("detached").GetProperty("sellerProfileId").ValueKind);
        Assert.Equal(JsonValueKind.Null, Item("detached").GetProperty("storeName").ValueKind);
        Assert.False(Item("detached").GetProperty("isSellerBanned").GetBoolean());
        Assert.True(Item("banned").GetProperty("isSellerBanned").GetBoolean());
        Assert.False(Item("visible").GetProperty("isSellerBanned").GetBoolean());
        Assert.Equal(seed.StoreName, Item("visible").GetProperty("storeName").GetString());
    }

    [Theory]
    [InlineData("active", "banned", "visible")]
    [InlineData("inactive", "detached", "inactive")]
    [InlineData("blocked", "blocked")]
    public async Task AdminList_FiltersByStatus(string status, params string[] expected)
    {
        var (seed, ids) = await SeedHiddenProductsAsync();

        var items = await GetAdminItemsAsync(
            CreateAdminClient(seed.SellerId),
            $"categoryId={seed.CategoryId}&status={status}");

        Assert.Equal(
            expected.Select(name => ids[name]),
            items.Select(item => item.GetProperty("id").GetInt32()));
    }

    [Theory]
    [InlineData("status=hidden", "Products.InvalidStatus")]
    [InlineData("status=0", "Products.InvalidStatus")]
    [InlineData("categoryId=0", "Products.InvalidCategoryId")]
    public async Task AdminList_InvalidFilter_Returns400(string query, string code)
    {
        var shop = await Host.SeedShopAsync();

        var response = await CreateAdminClient(shop.SellerId).GetAsync($"/api/admin/products?{query}");

        await ApiClientExtensions.AssertProblemAsync(response, HttpStatusCode.BadRequest, code);
    }
}
