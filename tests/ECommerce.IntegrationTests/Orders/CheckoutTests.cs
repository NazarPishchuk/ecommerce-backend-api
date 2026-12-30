using ECommerce.Application.DTOs.CartItems;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Application.Services;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Orders;

public sealed class CheckoutTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    [Fact]
    public async Task Checkout_CreatesUnpaidOrderWithReservationFromCheckoutTime()
    {
        var checkoutTime = Host.Clock.GetUtcNow();

        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 3);

        var order = await Host.GetOrderAsync(orderId);

        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal(checkoutTime + TimeSpan.FromMinutes(30), order.ReservationExpiresAtUtc);
        Assert.Null(order.PaymentAttemptId);
        Assert.Null(order.PaymentId);
        Assert.Null(order.PaidAtUtc);
        Assert.Equal(shop.OrderTotal, order.TotalAmount);
        Assert.Equal(7, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    /// <summary>The other request adds a product after checkout read the cart.</summary>
    [Fact]
    public async Task Checkout_KeepsAProductAddedAfterItReadTheCart()
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 3);
        var other = await Host.SeedShopAsync(stock: 10);

        var result = await CheckoutAsync(
            shop.CustomerId,
            nameof(ICartRepository.GetByUserIdWithItemsAsync),
            () => AddToCartAsync(shop.CustomerId, other.ProductId, 2));

        Assert.True(result.IsSuccess, result.Error?.Message);

        var ordered = await Host.QueryAsync(db => db.OrderItems
            .Where(item => item.SellerOrder.Order.UserId == shop.CustomerId)
            .Select(item => new { item.ProductId, item.Quantity })
            .ToListAsync());
        var item = Assert.Single(ordered);
        Assert.Equal((shop.ProductId, 3), (item.ProductId, item.Quantity));

        Assert.Equal([(other.ProductId, 2)], await GetCartAsync(shop.CustomerId));
        Assert.Equal(7, await Host.GetProductQuantityAsync(shop.ProductId));
        Assert.Equal(10, await Host.GetProductQuantityAsync(other.ProductId));
    }

    /// <summary>
    /// The second seller is banned after the seller check, before any stock is
    /// reserved. The first product (lower id) is reserved, then rolled back.
    /// </summary>
    [Fact]
    public async Task Checkout_WithASellerBannedBeforeStockReservation_ChangesNothing()
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 3);
        var banned = await Host.SeedShopAsync(stock: 10);
        Assert.True(shop.ProductId < banned.ProductId);
        await AddToCartAsync(shop.CustomerId, banned.ProductId, 2);

        var result = await CheckoutAsync(
            shop.CustomerId,
            nameof(ICartRepository.TryConsumeItemsAsync),
            () => Host.SetSellerBannedAsync(banned.SellerId, true));

        Assert.Equal("Order.CheckoutConflict", result.Error?.Code);
        Assert.Equal(ErrorType.Conflict, result.Error!.Type);

        Assert.False(await Host.QueryAsync(db => db.Orders
            .AnyAsync(order => order.UserId == shop.CustomerId)));
        Assert.Equal(
            [(shop.ProductId, 3), (banned.ProductId, 2)],
            await GetCartAsync(shop.CustomerId));
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
        Assert.Equal(10, await Host.GetProductQuantityAsync(banned.ProductId));
    }

    /// <summary>
    /// Checks out in its own scope; <paramref name="action"/> runs after the
    /// named cart repository method.
    /// </summary>
    private async Task<Result<GetOrderDto>> CheckoutAsync(
        string customerId,
        string afterMethod,
        Func<Task> action)
    {
        await using var scope = Host.ScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var service = ActivatorUtilities.CreateInstance<OrderService>(
            services,
            CartRepositoryHook.Wrap(
                services.GetRequiredService<ICartRepository>(),
                afterMethod,
                action));

        return await service.CheckoutAsync(customerId, CancellationToken.None);
    }

    private async Task AddToCartAsync(string customerId, int productId, int quantity)
    {
        var result = await Host.RunAsync<ICartService, Result>(service => service.AddCartItemAsync(
            customerId,
            new AddCartItemDto { ProductId = productId, Quantity = quantity },
            CancellationToken.None));

        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    /// <summary>The customer's cart items, by ascending product id.</summary>
    private Task<List<(int ProductId, int Quantity)>> GetCartAsync(string customerId) =>
        Host.QueryAsync(async db => (await db.CartItems
                .AsNoTracking()
                .Where(item => item.Cart.UserId == customerId)
                .OrderBy(item => item.ProductId)
                .ToListAsync())
            .Select(item => (item.ProductId, item.Quantity))
            .ToList());
}
