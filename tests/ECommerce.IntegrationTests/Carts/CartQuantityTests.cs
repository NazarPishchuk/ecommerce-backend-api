using ECommerce.Application.DTOs.CartItems;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Application.Services;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Carts;

/// <summary>Cart quantities against the stock, for new and existing items.</summary>
public sealed class CartQuantityTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private Task<Result> AddAsync(ShopFixture shop, int quantity) =>
        AddAsync(shop.CustomerId, shop.ProductId, quantity);

    private Task<int> GetCartQuantityAsync(ShopFixture shop) =>
        Host.QueryAsync(db => db.CartItems
            .Where(item => item.ProductId == shop.ProductId)
            .Select(item => item.Quantity)
            .SingleAsync());

    private Task<int> GetItemIdAsync(ShopFixture shop) =>
        Host.QueryAsync(db => db.CartItems
            .Where(item => item.ProductId == shop.ProductId)
            .Select(item => item.Id)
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

    [Fact]
    public async Task FirstAdd_AboveTheStock_CreatesNoItem()
    {
        var customer = await Host.SeedShopAsync();
        var shop = await Host.SeedShopAsync(stock: 10);

        AssertInsufficientStock(await AddAsync(customer.CustomerId, shop.ProductId, 11));
        Assert.Empty(await GetQuantitiesAsync(customer.CustomerId, shop.ProductId));

        Assert.True((await AddAsync(customer.CustomerId, shop.ProductId, 10)).IsSuccess);
        Assert.Equal([10], await GetQuantitiesAsync(customer.CustomerId, shop.ProductId));
    }

    [Fact]
    public async Task Increment_StopsAtTheStock()
    {
        var shop = await Host.SeedShopAsync(stock: 3, cartQuantity: 2);
        var itemId = await GetItemIdAsync(shop);

        Task<Result> IncrementAsync() => Host.RunAsync<ICartService, Result>(service =>
            service.IncrementCartItemAsync(itemId, shop.CustomerId, CancellationToken.None));

        Assert.True((await IncrementAsync()).IsSuccess);
        Assert.Equal(3, await GetCartQuantityAsync(shop));

        AssertInsufficientStock(await IncrementAsync());
        Assert.Equal(3, await GetCartQuantityAsync(shop));
    }

    [Fact]
    public async Task Decrement_OfTheLastUnit_RemovesTheItem()
    {
        var shop = await Host.SeedShopAsync(cartQuantity: 1);
        var itemId = await GetItemIdAsync(shop);

        var result = await Host.RunAsync<ICartService, Result>(service =>
            service.DecrementCartItemAsync(itemId, shop.CustomerId, CancellationToken.None));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Empty(await GetQuantitiesAsync(shop.CustomerId, shop.ProductId));
    }

    /// <summary>The other request adds units after the decrement read quantity 1.</summary>
    [Fact]
    public async Task Decrement_KeepsUnitsAddedAfterItReadTheLastOne()
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 1);
        var itemId = await GetItemIdAsync(shop);

        Result? added = null;

        await using var scope = Host.ScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var service = ActivatorUtilities.CreateInstance<CartService>(
            services,
            CartRepositoryHook.Wrap(
                services.GetRequiredService<ICartRepository>(),
                nameof(ICartRepository.GetItemByIdAsync),
                async () => added = await AddAsync(shop, 2)));

        var result = await service.DecrementCartItemAsync(
            itemId, shop.CustomerId, CancellationToken.None);

        Assert.True(added?.IsSuccess);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal([2], await GetQuantitiesAsync(shop.CustomerId, shop.ProductId));
    }

    /// <summary>
    /// The other request adds the same product after this one found no item
    /// in the cart, just before it inserts its own.
    /// </summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(4, false)]
    public async Task SimultaneousFirstAdds_ShareOneItem_WithinTheStock(int stock, bool bothFit)
    {
        var customerId = (await Host.SeedShopAsync()).CustomerId;
        var productId = (await Host.SeedShopAsync(stock)).ProductId;

        Result? other = null;

        await using var scope = Host.ScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var service = new CartService(
            CartRepositoryHook.Wrap(
                services.GetRequiredService<ICartRepository>(),
                nameof(ICartRepository.GetItemByProductIdAsync),
                async () => other = await AddAsync(customerId, productId, 2)),
            services.GetRequiredService<ISellerProfileRepository>(),
            services.GetRequiredService<IProductRepository>());

        var result = await service.AddCartItemAsync(
            customerId,
            new AddCartItemDto { ProductId = productId, Quantity = 3 },
            CancellationToken.None);

        Assert.NotNull(other);
        Assert.True(other.Value.IsSuccess, other.Value.Error?.Message);

        if (bothFit)
            Assert.True(result.IsSuccess, result.Error?.Message);
        else
            AssertInsufficientStock(result);

        Assert.Equal([bothFit ? 5 : 2], await GetQuantitiesAsync(customerId, productId));
    }

    private Task<Result> AddAsync(string customerId, int productId, int quantity) =>
        Host.RunAsync<ICartService, Result>(service => service.AddCartItemAsync(
            customerId,
            new AddCartItemDto { ProductId = productId, Quantity = quantity },
            CancellationToken.None));

    /// <summary>The quantity of every row of the product in the customer's cart.</summary>
    private Task<List<int>> GetQuantitiesAsync(string customerId, int productId) =>
        Host.QueryAsync(db => db.CartItems
            .Where(item => item.Cart.UserId == customerId && item.ProductId == productId)
            .Select(item => item.Quantity)
            .ToListAsync());
}
