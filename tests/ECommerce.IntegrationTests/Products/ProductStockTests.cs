using System.Net;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Infrastructure.Persistence;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// Seller changes of product details and stock while customers buy, cancel
/// and get orders rejected.
/// </summary>
public sealed class ProductStockTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static ApiFactory? _api;

    private Task<Result> AdjustAsync(int productId, string sellerId, int adjustment) =>
        Host.RunAsync<IProductService, Result>(service => service.AdjustStockAsync(
            productId,
            sellerId,
            new AdjustProductStockDto { Adjustment = adjustment },
            CancellationToken.None));

    private async Task CheckoutAsync(string customerId)
    {
        var checkout = await Host.RunAsync<IOrderService, Result>(async service =>
        {
            var result = await service.CheckoutAsync(customerId, CancellationToken.None);
            return result.IsSuccess ? Result.Success() : Result.Failure(result.Error!);
        });

        Assert.True(checkout.IsSuccess, checkout.Error?.Message);
    }

    private Task<int> GetCategoryIdAsync(int productId) =>
        Host.QueryAsync(db => db.Products
            .Where(product => product.Id == productId)
            .Select(product => product.CategoryId)
            .SingleAsync());

    private static void AssertRefused(Result result)
    {
        Assert.Equal("Product.InvalidStockAdjustment", result.Error?.Code);
        Assert.Equal(ErrorType.Conflict, result.Error!.Type);
    }

    [Fact]
    public async Task Edit_KeepsStockSoldAfterTheProductWasLoaded()
    {
        var shop = await Host.SeedShopAsync(stock: 10, cartQuantity: 3);
        var categoryId = await GetCategoryIdAsync(shop.ProductId);

        await using var scope = Host.ScopeFactory.CreateAsyncScope();

        // The update below reuses this tracked entity, still with stock 10:
        // the same state as a sale between its read and its save.
        var loaded = await scope.ServiceProvider
            .GetRequiredService<ECommerceDbContext>()
            .Products
            .SingleAsync(product => product.Id == shop.ProductId);

        await CheckoutAsync(shop.CustomerId);
        Assert.Equal(10, loaded.Quantity);

        var update = await scope.ServiceProvider
            .GetRequiredService<IProductService>()
            .UpdateProductAsync(
                shop.ProductId,
                shop.SellerId,
                new UpdateProductDto
                {
                    Name = "Renamed",
                    Description = "Updated",
                    Price = 20m,
                    CategoryId = categoryId
                },
                CancellationToken.None);

        Assert.True(update.IsSuccess, update.Error?.Message);

        var stored = await Host.QueryAsync(db => db.Products
            .AsNoTracking()
            .SingleAsync(product => product.Id == shop.ProductId));
        Assert.Equal("Updated", stored.Description);
        Assert.Equal(7, stored.Quantity);
    }

    [Fact]
    public async Task Adjustment_OutsideTheAllowedStockOrOfAnotherSeller_ChangesNothing()
    {
        var shop = await Host.SeedShopAsync(stock: 10);
        var other = await Host.SeedShopAsync();

        AssertRefused(await AdjustAsync(shop.ProductId, shop.SellerId, -11));
        AssertRefused(await AdjustAsync(shop.ProductId, shop.SellerId, int.MaxValue));
        Assert.Equal(
            "Product.NotFound",
            (await AdjustAsync(shop.ProductId, other.SellerId, 1)).Error?.Code);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));

        // Exactly the whole stock is allowed.
        Assert.True((await AdjustAsync(shop.ProductId, shop.SellerId, -10)).IsSuccess);
        Assert.Equal(0, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task Adjustment_LeavesRoomForUnitsOfPaidPendingOrders()
    {
        var rejected = (await Host.CreatePaidOrderAsync(int.MaxValue, 3)).SellerOrders[0];

        // Fits the available stock, but not together with the 3 reserved units.
        AssertRefused(await AdjustAsync(rejected.ProductId, rejected.SellerId, 1));
        Assert.Equal(int.MaxValue - 3, await Host.GetProductQuantityAsync(rejected.ProductId));

        var reject = await Host.RejectAsync(rejected.Id, rejected.SellerId);
        Assert.True(reject.IsSuccess, reject.Error?.Message);
        Assert.Equal(int.MaxValue, await Host.GetProductQuantityAsync(rejected.ProductId));

        // Confirmed units can no longer return, so they can be replaced.
        var confirmed = (await Host.CreatePaidOrderAsync(int.MaxValue, 3)).SellerOrders[0];
        var confirm = await Host.ConfirmAsync(confirmed.Id, confirmed.SellerId);
        Assert.True(confirm.IsSuccess, confirm.Error?.Message);

        AssertRefused(await AdjustAsync(confirmed.ProductId, confirmed.SellerId, 4));
        Assert.True((await AdjustAsync(confirmed.ProductId, confirmed.SellerId, 3)).IsSuccess);
        Assert.Equal(int.MaxValue, await Host.GetProductQuantityAsync(confirmed.ProductId));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Adjustment_CountsACheckoutCommittedBeforeItLocksTheProduct(
        int adjustment,
        bool allowed)
    {
        const int stock = int.MaxValue - 1;
        var shop = await Host.SeedShopAsync(stock, cartQuantity: 3, price: 1m);

        var hold = Host.Gate.HoldAfter(OrderQueryTags.SettledUnits);
        var adjust = Task.Run(() => AdjustAsync(shop.ProductId, shop.SellerId, adjustment));

        try
        {
            await hold.WaitUntilHeldAsync();
            await CheckoutAsync(shop.CustomerId).WaitAsync(Timeout);
        }
        finally
        {
            hold.Release();
        }

        var result = await adjust.WaitAsync(Timeout);

        if (allowed)
            Assert.True(result.IsSuccess, result.Error?.Message);
        else
            AssertRefused(result);

        Assert.Equal(
            stock - 3 + (allowed ? adjustment : 0),
            await Host.GetProductQuantityAsync(shop.ProductId));
    }

    /// <summary>
    /// EF Core creates databases with READ_COMMITTED_SNAPSHOT, so the
    /// adjustment does not wait for the cancellation: it sees the order as
    /// still pending and must keep room for its units.
    /// </summary>
    [Fact]
    public async Task Adjustment_DuringACancellation_LeavesRoomForItsUnits_WithoutDeadlock()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: int.MaxValue - 5, cartQuantity: 4);
        Assert.True(await Host.QueryAsync(db => db.Database
            .SqlQuery<bool>($"SELECT is_read_committed_snapshot_on AS [Value] FROM sys.databases WHERE database_id = DB_ID()")
            .SingleAsync()));

        // The cancellation has locked the seller order, not yet the product.
        var hold = Host.Gate.HoldAfter(SqlCommandGate.SellerOrderUpdate);
        var cancel = Task.Run(() => Host.CancelAsync(orderId, shop.CustomerId));

        try
        {
            await hold.WaitUntilHeldAsync();

            var fitting = await AdjustAsync(shop.ProductId, shop.SellerId, 5).WaitAsync(Timeout);
            var excessive = await AdjustAsync(shop.ProductId, shop.SellerId, 1).WaitAsync(Timeout);

            Assert.True(fitting.IsSuccess, fitting.Error?.Message);
            AssertRefused(excessive);
        }
        finally
        {
            hold.Release();
        }

        var cancelled = await cancel.WaitAsync(Timeout);

        Assert.True(cancelled.IsSuccess, cancelled.Error?.Message);
        Assert.Equal(int.MaxValue, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task Http_CreateWithNegativeStock_Returns400_AndSavesNothing()
    {
        var shop = await Host.SeedShopAsync();
        var categoryId = await GetCategoryIdAsync(shop.ProductId);

        var response = await (_api ??= new ApiFactory(Host.ConnectionString))
            .CreateClientFor(shop.SellerId, AppRoles.Seller)
            .PostAsync(
                "/api/products",
                ApiClientExtensions.Json(
                    $$"""{"name":"Created","description":"New","price":1,"quantity":-1,"categoryId":{{categoryId}}}"""));

        await ApiClientExtensions.AssertInvalidFieldAsync(response, "Quantity");
        Assert.Equal(1, await Host.QueryAsync(db => db.Products
            .CountAsync(product => product.CategoryId == categoryId)));
    }

    [Fact]
    public async Task Http_EditRejectsAQuantity_AndStockHasItsOwnEndpoint()
    {
        var shop = await Host.SeedShopAsync(stock: 10);
        var categoryId = await GetCategoryIdAsync(shop.ProductId);
        var client = (_api ??= new ApiFactory(Host.ConnectionString))
            .CreateClientFor(shop.SellerId, AppRoles.Seller);

        var edit = await client.PutAsync(
            $"/api/products/{shop.ProductId}",
            ApiClientExtensions.Json(
                $$"""{"name":"Renamed","description":"Updated","price":1,"quantity":99,"categoryId":{{categoryId}}}"""));
        var missing = await client.PatchAsync(
            $"/api/products/{shop.ProductId}/stock",
            ApiClientExtensions.Json("{}"));

        Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));

        var adjust = await client.PatchAsync(
            $"/api/products/{shop.ProductId}/stock",
            ApiClientExtensions.Json("""{"adjustment":-3}"""));

        Assert.Equal(HttpStatusCode.NoContent, adjust.StatusCode);
        Assert.Equal(7, await Host.GetProductQuantityAsync(shop.ProductId));
    }
}
