using ECommerce.Application.DTOs.CartItems;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Carts;

/// <summary>Adding to a product that is already in the cart.</summary>
public sealed class CartQuantityTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private Task<Result> AddAsync(ShopFixture shop, int quantity) =>
        Host.RunAsync<ICartService, Result>(service => service.AddCartItemAsync(
            shop.CustomerId,
            new AddCartItemDto { ProductId = shop.ProductId, Quantity = quantity },
            CancellationToken.None));

    private Task<int> GetCartQuantityAsync(ShopFixture shop) =>
        Host.QueryAsync(db => db.CartItems
            .Where(item => item.ProductId == shop.ProductId)
            .Select(item => item.Quantity)
            .SingleAsync());

    private static void AssertInsufficientStock(Result result)
    {
        Assert.Equal("Cart.InsufficientStock", result.Error?.Code);
        Assert.Equal(ErrorType.Conflict, result.Error!.Type);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(int.MaxValue)]
    public async Task Add_UpToTheStockOnly_WithoutOverflow(int stock)
    {
        var shop = await Host.SeedShopAsync(stock, cartQuantity: 2, price: 1m);

        AssertInsufficientStock(await AddAsync(shop, int.MaxValue));
        Assert.Equal(2, await GetCartQuantityAsync(shop));

        Assert.True((await AddAsync(shop, stock - 2)).IsSuccess);
        Assert.Equal(stock, await GetCartQuantityAsync(shop));
    }

    [Fact]
    public async Task ParallelAdds_NeverExceedTheStock()
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 2);

        var results = await Task
            .WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => AddAsync(shop, 1))))
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(8, results.Count(result => result.IsSuccess));
        Assert.All(results.Where(result => result.IsFailure), AssertInsufficientStock);
        Assert.Equal(10, await GetCartQuantityAsync(shop));
    }
}
