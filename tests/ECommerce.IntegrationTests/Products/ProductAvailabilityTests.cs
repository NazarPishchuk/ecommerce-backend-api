using ECommerce.Application.DTOs.CartItems;
using ECommerce.Application.DTOs.Carts;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// Products that became unavailable or short of stock after a customer put
/// them in the cart. <see cref="ProductCatalogTests"/> covers the catalog.
/// </summary>
public sealed class ProductAvailabilityTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const string Inactive = "inactive";
    private const string Blocked = "blocked";
    private const string BannedSeller = "bannedSeller";
    private const string DetachedSeller = "detachedSeller";

    private async Task MakeUnavailableAsync(ShopFixture shop, string reason)
    {
        if (reason == BannedSeller)
        {
            await Host.SetSellerBannedAsync(shop.SellerId, true);
            return;
        }

        await Host.QueryAsync(async db =>
        {
            var product = await db.Products.SingleAsync(product => product.Id == shop.ProductId);

            switch (reason)
            {
                case Inactive: product.IsActive = false; break;
                case Blocked: product.IsBlocked = true; break;
                case DetachedSeller: product.SellerProfileId = null; break;
                default: throw new ArgumentOutOfRangeException(nameof(reason), reason, null);
            }

            return await db.SaveChangesAsync();
        });
    }

    private Task<Result> AddAsync(string customerId, int productId, int quantity) =>
        Host.RunAsync<ICartService, Result>(service => service.AddCartItemAsync(
            customerId,
            new AddCartItemDto { ProductId = productId, Quantity = quantity },
            CancellationToken.None));

    private async Task<GetCartDto> GetCartAsync(string customerId) =>
        (await Host.RunAsync<ICartService, Result<GetCartDto>>(service =>
            service.GetMineAsync(customerId, CancellationToken.None))).Value!;

    /// <summary>
    /// A cart with 3 units of the shop's product (price 10, stock 10) and
    /// 2 of another, always available product (price 7, stock 10).
    /// </summary>
    private async Task<(ShopFixture Shop, int AvailableProductId)> SeedMixedCartAsync()
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 3, price: 10m);
        var available = (await Host.SeedCatalogAsync([new("Available", 7m)])).ProductIds[0];
        var added = await AddAsync(shop.CustomerId, available, 2);
        Assert.True(added.IsSuccess, added.Error?.Message);

        return (shop, available);
    }

    /// <summary>
    /// The shop's product has <paramref name="status"/> and only the other
    /// one counts in the total; checkout fails and changes nothing.
    /// </summary>
    private async Task AssertExcludedAndNotOrderedAsync(
        ShopFixture shop,
        int availableProductId,
        CartItemAvailabilityStatus status,
        string checkoutError)
    {
        async Task AssertCartAsync()
        {
            var cart = await GetCartAsync(shop.CustomerId);

            Assert.Equal(
                [
                    (shop.ProductId, 3, status),
                    (availableProductId, 2, CartItemAvailabilityStatus.Available)
                ],
                cart.Items
                    .OrderBy(item => item.ProductId)
                    .Select(item => (item.ProductId, item.Quantity, item.AvailabilityStatus)));
            Assert.Equal(14m, cart.TotalPrice);
        }

        await AssertCartAsync();
        var stock = await Host.GetProductQuantityAsync(shop.ProductId);

        var checkout = await Host.RunAsync<IOrderService, Result<GetOrderDto>>(service =>
            service.CheckoutAsync(shop.CustomerId, CancellationToken.None));

        Assert.Equal(checkoutError, checkout.Error?.Code);
        Assert.Equal(ErrorType.Conflict, checkout.Error!.Type);
        Assert.False(await Host.QueryAsync(db => db.Orders
            .AnyAsync(order => order.UserId == shop.CustomerId)));
        Assert.Equal(stock, await Host.GetProductQuantityAsync(shop.ProductId));
        Assert.Equal(10, await Host.GetProductQuantityAsync(availableProductId));
        await AssertCartAsync();
    }

    [Theory]
    [InlineData(Inactive)]
    [InlineData(Blocked)]
    [InlineData(BannedSeller)]
    [InlineData(DetachedSeller)]
    public async Task UnavailableProduct_IsNotFound_AndCannotBeAdded(string reason)
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 2);
        var newCustomerId = (await Host.SeedShopAsync()).CustomerId;
        var item = Assert.Single((await GetCartAsync(shop.CustomerId)).Items);
        await MakeUnavailableAsync(shop, reason);

        var details = await Host.RunAsync<IProductService, Result<GetProductDto>>(service =>
            service.GetByIdAsync(shop.ProductId, CancellationToken.None));
        var firstAdd = await AddAsync(newCustomerId, shop.ProductId, 1);
        var repeatedAdd = await AddAsync(shop.CustomerId, shop.ProductId, 1);
        var increment = await Host.RunAsync<ICartService, Result>(service =>
            service.IncrementCartItemAsync(item.Id, shop.CustomerId, CancellationToken.None));

        Assert.All(new[] { details.Error, firstAdd.Error, repeatedAdd.Error }, error =>
        {
            Assert.Equal("Product.NotFound", error?.Code);
            Assert.Equal(ErrorType.NotFound, error!.Type);
        });
        Assert.Equal("Product.Unavailable", increment.Error?.Code);
        Assert.Equal(ErrorType.Conflict, increment.Error!.Type);

        // Only the item that was already there, with its old quantity.
        Assert.Equal([2], await Host.QueryAsync(db => db.CartItems
            .Where(cartItem => cartItem.ProductId == shop.ProductId)
            .Select(cartItem => cartItem.Quantity)
            .ToListAsync()));
    }

    [Theory]
    [InlineData(Inactive, "CartItem.Unavailable")]
    [InlineData(Blocked, "CartItem.Unavailable")]
    [InlineData(BannedSeller, "Order.SellerUnavailable")]
    [InlineData(DetachedSeller, "CartItem.Unavailable")]
    public async Task UnavailableProductInTheCart_IsNotInTheTotal_AndStopsCheckout(
        string reason,
        string checkoutError)
    {
        var (shop, available) = await SeedMixedCartAsync();
        await MakeUnavailableAsync(shop, reason);

        await AssertExcludedAndNotOrderedAsync(
            shop, available, CartItemAvailabilityStatus.Unavailable, checkoutError);
    }

    [Theory]
    [InlineData(2, CartItemAvailabilityStatus.InsufficientStock)]
    [InlineData(0, CartItemAvailabilityStatus.OutOfStock)]
    public async Task StockBelowTheCartQuantity_IsNotInTheTotal_AndStopsCheckout(
        int stock,
        CartItemAvailabilityStatus status)
    {
        var (shop, available) = await SeedMixedCartAsync();
        var adjusted = await Host.RunAsync<IProductService, Result>(service => service.AdjustStockAsync(
            shop.ProductId,
            shop.SellerId,
            new AdjustProductStockDto { Adjustment = stock - 10 },
            CancellationToken.None));
        Assert.True(adjusted.IsSuccess, adjusted.Error?.Message);

        await AssertExcludedAndNotOrderedAsync(
            shop, available, status, "Order.InsufficientStock");
    }
}
