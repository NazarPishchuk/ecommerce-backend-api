using System.Globalization;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// The public catalog filters, sorts and pages visible products in SQL.
/// Tests of one class share a database, so every test seeds its own
/// category and filters by it.
/// </summary>
public sealed class ProductCatalogTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private async Task<PagedResult<GetProductListDto>> CatalogAsync(GetProductsQuery query)
    {
        var result = await Host.RunAsync<IProductService, Result<PagedResult<GetProductListDto>>>(
            service => service.GetCatalogAsync(query, CancellationToken.None));

        Assert.True(result.IsSuccess, result.Error?.Message);

        return result.Value!;
    }

    private static decimal? Price(string? value) =>
        value is null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>Indexes 0..5 of the products used by the filter tests.</summary>
    private Task<CatalogSeed> SeedFilterCatalogAsync() =>
        Host.SeedCatalogAsync(
        [
            new("Red Lamp", 10.00m, Quantity: 5),
            new("red lampshade", 25.50m, Quantity: 0),
            new("Blue Chair", 25.51m, Quantity: 3),
            new("100% Cotton_Shirt", 40.00m, Quantity: 20),
            new("1000 Cotton Shirt", 9.99m, Quantity: 1),
            new("Lamp Table", 30.00m, Quantity: 2)
        ]);

    private static void AssertNewestFirst(
        CatalogSeed seed,
        int[] expectedIndexes,
        PagedResult<GetProductListDto> page)
    {
        Assert.Equal(
            expectedIndexes.Select(index => seed.ProductIds[index]).OrderDescending(),
            page.Items.Select(item => item.Id));
        Assert.Equal(expectedIndexes.Length, page.TotalCount);
    }

    [Theory]
    [InlineData("lamp", null, null, null, new[] { 0, 1, 5 })]
    [InlineData("  LAMP ", null, null, null, new[] { 0, 1, 5 })]
    [InlineData("100%", null, null, null, new[] { 3 })]
    [InlineData("_Shirt", null, null, null, new[] { 3 })]
    [InlineData("   ", null, null, null, new[] { 0, 1, 2, 3, 4, 5 })]
    [InlineData(null, "25.50", null, null, new[] { 1, 2, 3, 5 })]
    [InlineData(null, null, "25.50", null, new[] { 0, 1, 4 })]
    [InlineData(null, "25.50", "25.50", null, new[] { 1 })]
    [InlineData(null, "25.501", null, null, new[] { 2, 3, 5 })]
    [InlineData(null, null, "25.509", null, new[] { 0, 1, 4 })]
    [InlineData(null, null, null, true, new[] { 0, 2, 3, 4, 5 })]
    [InlineData(null, null, null, false, new[] { 1 })]
    public async Task SingleFilter_ReturnsOnlyMatchingProducts(
        string? search,
        string? minPrice,
        string? maxPrice,
        bool? inStock,
        int[] expected)
    {
        var seed = await SeedFilterCatalogAsync();

        var page = await CatalogAsync(new GetProductsQuery
        {
            CategoryId = seed.CategoryId,
            Search = search,
            MinPrice = Price(minPrice),
            MaxPrice = Price(maxPrice),
            InStock = inStock
        });

        AssertNewestFirst(seed, expected, page);
    }

    [Fact]
    public async Task CombinedFilters_AllApply()
    {
        var seed = await SeedFilterCatalogAsync();

        // "a" matches 0, 1, 2, 5; minPrice drops 0, maxPrice drops 5, inStock drops 1.
        var page = await CatalogAsync(new GetProductsQuery
        {
            CategoryId = seed.CategoryId,
            Search = "a",
            MinPrice = 10.01m,
            MaxPrice = 29.99m,
            InStock = true
        });

        AssertNewestFirst(seed, [2], page);
    }

    [Fact]
    public async Task CategoryFilter_ReturnsOnlyThatCategory_AndAnUnknownCategoryIsEmpty()
    {
        var first = await Host.SeedCatalogAsync([new("Kettle", 20m)]);
        var second = await Host.SeedCatalogAsync([new("Kettle", 20m)]);

        Assert.Equal(
            first.ProductIds,
            (await CatalogAsync(new GetProductsQuery { CategoryId = first.CategoryId })).Items.Select(item => item.Id));
        Assert.Equal(
            second.ProductIds,
            (await CatalogAsync(new GetProductsQuery { CategoryId = second.CategoryId })).Items.Select(item => item.Id));

        var unknown = await CatalogAsync(new GetProductsQuery { CategoryId = int.MaxValue });
        Assert.Empty(unknown.Items);
        Assert.Equal(0, unknown.TotalCount);
        Assert.Equal(0, unknown.TotalPages);
    }

    [Fact]
    public async Task SellerFilter_ReturnsOnlyThatSeller_AndCombinesWithOtherFilters()
    {
        var first = await Host.SeedCatalogAsync([new("Kettle", 20m), new("Toaster", 30m)]);
        var second = await Host.SeedCatalogAsync([new("Kettle", 20m)], first.CategoryId);

        AssertNewestFirst(
            first,
            [0, 1],
            await CatalogAsync(new GetProductsQuery { SellerProfileId = first.SellerProfileId }));
        AssertNewestFirst(
            second,
            [0],
            await CatalogAsync(new GetProductsQuery { SellerProfileId = second.SellerProfileId }));

        // The search alone matches both sellers, the seller alone both products.
        AssertNewestFirst(
            first,
            [0],
            await CatalogAsync(new GetProductsQuery
            {
                SellerProfileId = first.SellerProfileId,
                Search = "kettle"
            }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SellerFilter_ForAnUnknownOrBannedSeller_IsEmpty(bool banned)
    {
        var sellerProfileId = int.MaxValue;

        if (banned)
        {
            var seed = await Host.SeedCatalogAsync([new("Kettle", 20m)]);
            await Host.SetSellerBannedAsync(seed.SellerId, true);
            sellerProfileId = seed.SellerProfileId;
        }

        var page = await CatalogAsync(new GetProductsQuery { SellerProfileId = sellerProfileId });

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
        Assert.Equal(0, page.TotalPages);
    }

    [Theory]
    [InlineData(null, new[] { 3, 2, 1, 0 })]
    [InlineData("newest", new[] { 3, 2, 1, 0 })]
    [InlineData("priceAsc", new[] { 1, 2, 0, 3 })]
    [InlineData("PRICEDESC", new[] { 0, 3, 1, 2 })]
    [InlineData("name", new[] { 3, 1, 2, 0 })]
    public async Task Sort_OrdersByTheKey_ThenById(string? sort, int[] expected)
    {
        // Equal prices (1/2 and 0/3) and equal names (1/2) leave the order to the id.
        var seed = await Host.SeedCatalogAsync(
        [
            new("Gamma", 20m),
            new("Beta", 10m),
            new("Beta", 10m),
            new("Alpha", 20m)
        ]);

        var page = await CatalogAsync(new GetProductsQuery { CategoryId = seed.CategoryId, Sort = sort });

        Assert.Equal(
            expected.Select(index => seed.ProductIds[index]),
            page.Items.Select(item => item.Id));
    }

    [Theory]
    [InlineData("newest")]
    [InlineData("priceAsc")]
    [InlineData("priceDesc")]
    [InlineData("name")]
    public async Task Pages_OfTiedRows_NeitherOverlapNorSkip(string sort)
    {
        var seed = await Host.SeedCatalogAsync(
            Enumerable.Range(0, 7).Select(_ => new CatalogProduct("Same", 5m)).ToList());

        var pages = new List<PagedResult<GetProductListDto>>();

        for (var number = 1; number <= 4; number++)
        {
            pages.Add(await CatalogAsync(new GetProductsQuery
            {
                CategoryId = seed.CategoryId,
                Sort = sort,
                Page = number,
                PageSize = 3
            }));
        }

        Assert.Equal([3, 3, 1, 0], pages.Select(page => page.Items.Count));
        Assert.All(pages, page =>
        {
            Assert.Equal(7, page.TotalCount);
            Assert.Equal(3, page.TotalPages);
            Assert.Equal(3, page.PageSize);
        });

        var expected = sort == "newest"
            ? seed.ProductIds.OrderDescending()
            : seed.ProductIds.Order();

        Assert.Equal(expected, pages.SelectMany(page => page.Items).Select(item => item.Id));
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("blocked")]
    [InlineData("bannedSeller")]
    [InlineData("detachedSeller")]
    public async Task HiddenProducts_AreNeitherListedNorCounted(string reason)
    {
        var visible = await Host.SeedCatalogAsync([new("Visible", 10m)]);
        var hidden = await Host.SeedCatalogAsync(
            [new("Hidden", 10m, IsActive: reason != "inactive", IsBlocked: reason == "blocked")],
            visible.CategoryId);

        if (reason == "bannedSeller")
            await Host.SetSellerBannedAsync(hidden.SellerId, true);

        if (reason == "detachedSeller")
        {
            await Host.QueryAsync(db => db.Products
                .Where(product => product.Id == hidden.ProductIds[0])
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    product => product.SellerProfileId,
                    (int?)null)));
        }

        var page = await CatalogAsync(new GetProductsQuery { CategoryId = visible.CategoryId });

        Assert.Equal(visible.ProductIds, page.Items.Select(item => item.Id));
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(1, page.TotalPages);
    }

    [Fact]
    public async Task Items_AreProjectedWithCategoryStoreStockStatusAndImage()
    {
        var seed = await Host.SeedCatalogAsync(
        [
            new("Sold out", 1.50m, Quantity: 0),
            new("Almost gone", 2.25m, Quantity: 5),
            new("Plenty", 3m, Quantity: 6, ImageUrl: "/images/products/plenty.webp")
        ]);

        var page = await CatalogAsync(new GetProductsQuery { CategoryId = seed.CategoryId, Sort = "priceAsc" });

        Assert.Collection(
            page.Items,
            item => AssertItem(item, 0, "Sold out", 1.50m, StockStatus.OutOfStock),
            item => AssertItem(item, 1, "Almost gone", 2.25m, StockStatus.LowStock),
            item => AssertItem(item, 2, "Plenty", 3m, StockStatus.InStock, "/images/products/plenty.webp"));

        void AssertItem(
            GetProductListDto item,
            int index,
            string name,
            decimal price,
            StockStatus stockStatus,
            string? imageUrl = null)
        {
            Assert.Equal(seed.ProductIds[index], item.Id);
            Assert.Equal(name, item.Name);
            Assert.Equal(price, item.Price);
            Assert.Equal(stockStatus, item.StockStatus);
            Assert.Equal(imageUrl, item.ImageUrl);
            Assert.Equal(seed.CategoryName, item.CategoryName);
            Assert.Equal(seed.SellerProfileId, item.SellerProfileId);
            Assert.Equal(seed.StoreName, item.StoreName);
        }
    }
}
