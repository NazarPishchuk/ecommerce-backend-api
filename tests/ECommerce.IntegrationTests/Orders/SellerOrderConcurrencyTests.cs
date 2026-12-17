using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Persistence;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Concurrent seller operations on one order, each in its own scope and
/// connection. The first is held inside its transaction right after it
/// locked the order row; SQL Server must show the second waiting for that
/// lock (<c>LCK_M_U</c>) before the first is released. The final database
/// state is asserted.
/// </summary>
public sealed class SellerOrderConcurrencyTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const int Stock = 10;

    /// <summary>
    /// Runs <paramref name="first"/> until it holds the order lock, then
    /// <paramref name="second"/> until it waits for that lock, then lets both finish.
    /// </summary>
    private async Task<(Result First, Result Second)> SerializedAsync(
        Func<Task<Result>> first,
        Func<Task<Result>> second)
    {
        var hold = Host.Gate.HoldAfter(OrderQueryTags.Lock);
        var seen = Host.Gate.SessionsOf(OrderQueryTags.Lock).Length;

        var firstTask = Task.Run(first);
        Task<Result>? secondTask = null;

        try
        {
            var firstSession = (await hold.WaitUntilHeldAsync())[0];

            secondTask = Task.Run(second);
            var secondSession = (await Host.Gate.WaitForSessionsAsync(OrderQueryTags.Lock, seen + 2))[seen + 1];

            await SqlLockWaits.WaitUntilBlockedAsync(Host.ConnectionString, secondSession, firstSession, "LCK_M_U");
            Assert.False(secondTask.IsCompleted);
        }
        finally
        {
            hold.Release();
        }

        return (await firstTask, await secondTask!);
    }

    [Fact]
    public async Task ConcurrentRejects_OfOneSellerOrder_RejectAndRefundOnce()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var a = order.SellerOrders[0];

        var (first, second) = await SerializedAsync(
            () => Host.RejectAsync(a.Id, a.SellerId),
            () => Host.RejectAsync(a.Id, a.SellerId));

        Assert.True(first.IsSuccess);
        Assert.Equal("SellerOrder.Conflict", second.Error!.Code);
        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));

        var (_, command) = Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal((await Host.GetSellerOrderAsync(a.Id)).RefundId, command.RefundId);
    }

    [Fact]
    public async Task ConfirmAndReject_OfOneSellerOrder_OnlyTheFirstWins()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var a = order.SellerOrders[0];

        var (confirm, reject) = await SerializedAsync(
            () => Host.ConfirmAsync(a.Id, a.SellerId),
            () => Host.RejectAsync(a.Id, a.SellerId));

        Assert.True(confirm.IsSuccess);
        Assert.Equal("SellerOrder.Conflict", reject.Error!.Code);

        var stored = await Host.GetSellerOrderAsync(a.Id);
        Assert.Equal(SellerOrderStatus.Confirmed, stored.Status);
        Assert.Equal(SellerOrderRefundStatus.None, stored.RefundStatus);
        Assert.Equal(Stock - 5, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Empty(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal(OrderStatus.Processing, (await Host.GetOrderAsync(order.OrderId)).Status);
    }

    [Fact]
    public async Task RejectAndConfirm_OfOneSellerOrder_OnlyTheFirstWins()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var a = order.SellerOrders[0];

        var (reject, confirm) = await SerializedAsync(
            () => Host.RejectAsync(a.Id, a.SellerId),
            () => Host.ConfirmAsync(a.Id, a.SellerId));

        Assert.True(reject.IsSuccess);
        Assert.Equal("SellerOrder.Conflict", confirm.Error!.Code);
        Assert.Equal(SellerOrderStatus.Rejected, (await Host.GetSellerOrderAsync(a.Id)).Status);
        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal(OrderStatus.Rejected, (await Host.GetOrderAsync(order.OrderId)).Status);
    }

    [Fact]
    public async Task RejectsOfSiblingSellerOrders_RunOneAfterTheOther_AndBothSucceed()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 6, 4);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);

        var (first, second) = await SerializedAsync(
            () => Host.RejectAsync(a.Id, a.SellerId),
            () => Host.RejectAsync(b.Id, b.SellerId));

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);

        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Equal(Stock, await Host.GetProductQuantityAsync(b.ProductId));
        Assert.Equal(OrderStatus.Rejected, (await Host.GetOrderAsync(order.OrderId)).Status);

        var requests = await Host.GetRefundRequestsAsync(order.OrderId);
        Assert.Equal(2, requests.Count);
        var refundA = (await Host.GetSellerOrderAsync(a.Id)).RefundId!.Value;
        var refundB = (await Host.GetSellerOrderAsync(b.Id)).RefundId!.Value;
        Assert.NotEqual(refundA, refundB);
        Assert.Equal(60m, Assert.Single(requests, request => request.Command.RefundId == refundA).Command.Amount);
        Assert.Equal(40m, Assert.Single(requests, request => request.Command.RefundId == refundB).Command.Amount);
    }

    [Fact]
    public async Task ConfirmAndRejectOfSiblingSellerOrders_EndProcessing()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 6, 4);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);

        var (confirm, reject) = await SerializedAsync(
            () => Host.ConfirmAsync(a.Id, a.SellerId),
            () => Host.RejectAsync(b.Id, b.SellerId));

        Assert.True(confirm.IsSuccess);
        Assert.True(reject.IsSuccess);
        Assert.Equal(OrderStatus.Processing, (await Host.GetOrderAsync(order.OrderId)).Status);
        Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
    }
}
