using ECommerce.Application.DTOs.Carts;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// The image path of a product outside the catalog list, which
/// <see cref="ProductCatalogTests"/> covers.
/// </summary>
public sealed class ProductImageTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    [Fact]
    public async Task SellerUpdate_KeepsTheImage_InProductAndCartResponses()
    {
        const string imageUrl = "/images/products/headphones.webp";

        var shop = await Host.SeedShopAsync();
        await Host.QueryAsync(db => db.Products
            .Where(product => product.Id == shop.ProductId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(product => product.ImageUrl, imageUrl)));
        var categoryId = await Host.QueryAsync(db => db.Products
            .Where(product => product.Id == shop.ProductId)
            .Select(product => product.CategoryId)
            .SingleAsync());

        var update = await Host.RunAsync<IProductService, Result>(service => service.UpdateProductAsync(
            shop.ProductId,
            shop.SellerId,
            new UpdateProductDto
            {
                Name = "Renamed",
                Description = "Updated",
                Price = 20m,
                Quantity = 7,
                CategoryId = categoryId
            },
            CancellationToken.None));
        Assert.True(update.IsSuccess, update.Error?.Message);

        var mine = await Host.RunAsync<IProductService, Result<GetSellerProductDto>>(
            service => service.GetMineByIdAsync(shop.ProductId, shop.SellerId, CancellationToken.None));
        var details = await Host.RunAsync<IProductService, Result<GetProductDto>>(
            service => service.GetByIdAsync(shop.ProductId, CancellationToken.None));
        var cart = await Host.RunAsync<ICartService, Result<GetCartDto>>(
            service => service.GetMineAsync(shop.CustomerId, CancellationToken.None));

        Assert.Equal("Renamed", mine.Value!.Name);
        Assert.Equal(imageUrl, mine.Value.ImageUrl);
        Assert.Equal(imageUrl, details.Value!.ImageUrl);
        Assert.Equal(imageUrl, Assert.Single(cart.Value!.Items).ImageUrl);
    }
}
