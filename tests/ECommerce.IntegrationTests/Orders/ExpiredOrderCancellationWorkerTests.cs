using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Orders;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Cycles of <see cref="ExpiredOrderCancellationWorker"/>, run one at a
/// time on the host clock. Every test first cancels whatever earlier tests
/// of the class left expired, so the cycle counts only see its own orders.
/// </summary>
public sealed class ExpiredOrderCancellationWorkerTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private static readonly TimeSpan PastTheGracePeriod = TimeSpan.FromHours(1);

    private Task<ExpiredOrderCancellationCycle> RunCycleAsync(int batchSize = 100)
    {
        return Host.CreateExpirationWorker(batchSize)
            .CancelExpiredOrdersAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Cycle_CancelsExpiredOrdersOnly()
    {
        await Host.DrainExpiredOrdersAsync();
        var (expiredShop, expired) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var (paidShop, paid) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var paidAttempt = (await Host.PayAsync(paid, paidShop.CustomerId)).Value!.PaymentId;
        await Host.PublishAsync(ApiTestHost.Succeeded(paid, paidAttempt, paidShop.OrderTotal));
        var (pendingShop, inGrace) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var inGraceAttempt = (await Host.PayAsync(inGrace, pendingShop.CustomerId)).Value!.PaymentId;
        Host.Clock.Advance(Host.Reservation.Ttl);
        var (freshShop, fresh) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);

        var cycle = await RunCycleAsync();

        Assert.Equal(new ExpiredOrderCancellationCycle(1, 0, 0), cycle);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(expired)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(expiredShop.ProductId));
        Assert.Equal(OrderPaymentStatus.Paid, (await Host.GetOrderAsync(paid)).PaymentStatus);
        Assert.Equal(6, await Host.GetProductQuantityAsync(paidShop.ProductId));
        var pending = await Host.GetOrderAsync(inGrace);
        Assert.Equal(OrderStatus.Pending, pending.Status);
        Assert.Equal(inGraceAttempt, pending.PaymentAttemptId);
        Assert.Equal(OrderStatus.Pending, (await Host.GetOrderAsync(fresh)).Status);
        Assert.Equal(6, await Host.GetProductQuantityAsync(freshShop.ProductId));

        Host.Clock.Advance(Host.Reservation.PaymentPendingGracePeriod);
        var afterGrace = await RunCycleAsync();

        Assert.Equal(new ExpiredOrderCancellationCycle(1, 0, 0), afterGrace);
        var cancelled = await Host.GetOrderAsync(inGrace);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, cancelled.PaymentStatus);
        Assert.Equal(inGraceAttempt, cancelled.PaymentAttemptId);
        Assert.Equal(10, await Host.GetProductQuantityAsync(pendingShop.ProductId));
    }

    [Fact]
    public async Task RepeatedCycles_ReturnTheStockOnce()
    {
        await Host.DrainExpiredOrdersAsync();
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        Host.Clock.Advance(PastTheGracePeriod);

        var first = await RunCycleAsync();
        var second = await RunCycleAsync();

        Assert.Equal(1, first.Cancelled);
        Assert.Equal(new ExpiredOrderCancellationCycle(0, 0, 0), second);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task OneCycle_VisitsEveryPage_InDeadlineThenIdOrder()
    {
        await Host.DrainExpiredOrdersAsync();
        var orders = new List<(ShopFixture Shop, int OrderId)>();
        for (var i = 0; i < 5; i++)
            orders.Add(await Host.CreateOrderAsync(stock: 10, cartQuantity: 4));

        // Deadlines against the id order; orders[2] and orders[3] share a
        // deadline across the boundary of the first two pages of two.
        var start = Host.Clock.GetUtcNow() - TimeSpan.FromHours(2);
        int[] offsets = [3, 2, 1, 1, 0];
        for (var i = 0; i < orders.Count; i++)
        {
            await Host.SetReservationExpiresAtAsync(
                orders[i].OrderId,
                start + TimeSpan.FromMinutes(offsets[i]));
        }

        var cycle = await RunCycleAsync(batchSize: 2);

        Assert.Equal(new ExpiredOrderCancellationCycle(5, 0, 0), cycle);
        Assert.Equal(
            new[] { 4, 2, 3, 1, 0 }.Select(i => orders[i].Shop.ProductId),
            Host.StockFaults.IncreasedProducts);
        foreach (var (shop, orderId) in orders)
        {
            Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
            Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
        }
    }

    [Fact]
    public async Task OrdersThatKeepFailing_DoNotStarveNewerExpiredOrders()
    {
        await Host.DrainExpiredOrdersAsync();
        var (oldestShop, oldest) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        Host.Clock.Advance(TimeSpan.FromSeconds(1));
        var (olderShop, older) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        Host.Clock.Advance(TimeSpan.FromSeconds(1));
        var (newerShop, newer) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        Host.Clock.Advance(PastTheGracePeriod);
        // The two oldest orders fill the whole first page and fail.
        Host.StockFaults.FailStockReturnOf(oldestShop.ProductId, olderShop.ProductId);

        var cycle = await RunCycleAsync(batchSize: 2);

        Assert.Equal(new ExpiredOrderCancellationCycle(1, 0, 2), cycle);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(newer)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(newerShop.ProductId));
        Assert.Equal(OrderStatus.Pending, (await Host.GetOrderAsync(oldest)).Status);
        Assert.Equal(OrderStatus.Pending, (await Host.GetOrderAsync(older)).Status);
        Assert.Equal(6, await Host.GetProductQuantityAsync(oldestShop.ProductId));
        Assert.Equal(6, await Host.GetProductQuantityAsync(olderShop.ProductId));

        // The failed orders are retried by the next cycle.
        Host.StockFaults.Reset();
        var retry = await RunCycleAsync(batchSize: 2);

        Assert.Equal(new ExpiredOrderCancellationCycle(2, 0, 0), retry);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(oldest)).Status);
        Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(older)).Status);
        Assert.Equal(10, await Host.GetProductQuantityAsync(oldestShop.ProductId));
        Assert.Equal(10, await Host.GetProductQuantityAsync(olderShop.ProductId));
    }

    [Fact]
    public async Task TwoWorkersInParallel_CancelEveryOrderOnce()
    {
        await Host.DrainExpiredOrdersAsync();
        var orders = new List<(ShopFixture Shop, int OrderId)>();
        for (var i = 0; i < 20; i++)
            orders.Add(await Host.CreateOrderAsync(stock: 10, cartQuantity: 4));
        Host.Clock.Advance(PastTheGracePeriod);

        var cycles = await Task.WhenAll(
            Task.Run(() => RunCycleAsync(batchSize: 5)),
            Task.Run(() => RunCycleAsync(batchSize: 5)));

        Assert.Equal(20, cycles.Sum(cycle => cycle.Cancelled));
        Assert.All(cycles, cycle => Assert.Equal(0, cycle.Failed));
        Assert.Equal(20, Host.StockFaults.IncreasedProducts.Count);
        foreach (var (shop, orderId) in orders)
        {
            Assert.Equal(OrderStatus.Cancelled, (await Host.GetOrderAsync(orderId)).Status);
            Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
        }
    }
}
