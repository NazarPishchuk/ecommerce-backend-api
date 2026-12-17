using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Persistence;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Refund outcomes from PaymentService applied to seller orders and to the
/// order's payment status. Only succeeded refunds count; stock is never
/// touched (it was returned at rejection). Final database state is asserted.
/// </summary>
public sealed class RefundOutcomeTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const int Stock = 10;

    /// <summary>A paid 60/40 order whose seller orders were both rejected.</summary>
    private async Task<(PaidOrder Order, RefundRequested A, RefundRequested B)> RejectBothAsync(int a = 6, int b = 4)
    {
        var order = await Host.CreatePaidOrderAsync(Stock, a, b);

        foreach (var sellerOrder in order.SellerOrders)
            Assert.True((await Host.RejectAsync(sellerOrder.Id, sellerOrder.SellerId)).IsSuccess);

        return (
            order,
            await Host.GetRefundRequestAsync(order, order.SellerOrders[0]),
            await Host.GetRefundRequestAsync(order, order.SellerOrders[1]));
    }

    private async Task AssertStockReturnedOnceAsync(PaidOrder order)
    {
        foreach (var sellerOrder in order.SellerOrders)
            Assert.Equal(Stock, await Host.GetProductQuantityAsync(sellerOrder.ProductId));
    }

    [Fact]
    public async Task RefundSucceeded_MarksTheSellerOrderRefunded_AndThePaymentPartiallyRefunded()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 6, 4);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);
        await Host.RejectAsync(a.Id, a.SellerId);
        var command = await Host.GetRefundRequestAsync(order, a);
        var paidBefore = await Host.GetOrderAsync(order.OrderId);
        var completedAt = new DateTime(2026, 12, 3, 8, 15, 30, DateTimeKind.Utc);
        var message = ApiTestHost.RefundSucceededFor(command, completedAt);

        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(message));

        var refunded = await Host.GetSellerOrderAsync(a.Id);
        Assert.Equal(SellerOrderRefundStatus.Succeeded, refunded.RefundStatus);
        Assert.Equal(new DateTimeOffset(completedAt), refunded.RefundedAtUtc);
        Assert.Equal(SellerOrderStatus.Rejected, refunded.Status);

        var stored = await Host.GetOrderAsync(order.OrderId);
        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, stored.PaymentStatus);
        Assert.Equal(paidBefore.PaymentId, stored.PaymentId);
        Assert.Equal(paidBefore.PaidAtUtc, stored.PaidAtUtc);
        Assert.Equal(paidBefore.TotalAmount, stored.TotalAmount);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));

        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Equal(Stock - 4, await Host.GetProductQuantityAsync(b.ProductId));

        // The other seller can still confirm their part.
        Assert.True((await Host.ConfirmAsync(b.Id, b.SellerId)).IsSuccess);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothRefundsSucceeded_InEitherOrder_RefundTheOrder(bool aFirst)
    {
        var (order, a, b) = await RejectBothAsync(7, 3);
        var (first, second) = aFirst ? (a, b) : (b, a);

        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(ApiTestHost.RefundSucceededFor(first)));
        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);

        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(ApiTestHost.RefundSucceededFor(second)));

        var stored = await Host.GetOrderAsync(order.OrderId);
        Assert.Equal(OrderPaymentStatus.Refunded, stored.PaymentStatus);
        Assert.Equal(OrderStatus.Rejected, stored.Status);
        Assert.NotNull(stored.PaymentId);
        await AssertStockReturnedOnceAsync(order);
    }

    [Fact]
    public async Task OneSucceededOneFailed_IsPartiallyRefunded()
    {
        var (order, a, b) = await RejectBothAsync();

        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(ApiTestHost.RefundSucceededFor(a)));
        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(ApiTestHost.RefundFailedFor(b)));

        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
        Assert.Equal(SellerOrderRefundStatus.Succeeded, (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundStatus);

        var failed = await Host.GetSellerOrderAsync(order.SellerOrders[1].Id);
        Assert.Equal(SellerOrderRefundStatus.Failed, failed.RefundStatus);
        Assert.Null(failed.RefundedAtUtc);
        await AssertStockReturnedOnceAsync(order);
    }

    [Fact]
    public async Task RefundFailed_ChangesNeitherThePaymentStatusNorTheStock()
    {
        var (order, a, _) = await RejectBothAsync();

        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(ApiTestHost.RefundFailedFor(a)));

        Assert.Equal(SellerOrderRefundStatus.Failed, (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundStatus);
        Assert.Equal(OrderPaymentStatus.Paid, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
        await AssertStockReturnedOnceAsync(order);
    }

    [Fact]
    public async Task SameMessageTwice_IsAppliedOnce()
    {
        var (order, a, _) = await RejectBothAsync();
        var message = ApiTestHost.RefundSucceededFor(a);

        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(message));
        Assert.Equal(PaymentEventHandlingResult.AlreadyProcessed, await Host.PublishAsync(message));

        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }

    [Fact]
    public async Task SameOutcomeUnderANewMessageId_IsAlreadyProcessed()
    {
        var (order, a, _) = await RejectBothAsync();
        var first = ApiTestHost.RefundSucceededFor(a);
        await Host.PublishAsync(first);
        var refundedAt = (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundedAtUtc;

        var again = ApiTestHost.RefundSucceededFor(a, new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(PaymentEventHandlingResult.AlreadyProcessed, await Host.PublishAsync(again));
        Assert.Equal(refundedAt, (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundedAtUtc);
        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OppositeOutcome_IsAConflict_AndTheStoredOutcomeIsKept(bool succeededFirst)
    {
        var (order, a, _) = await RejectBothAsync();
        var applied = succeededFirst
            ? await Host.PublishAsync(ApiTestHost.RefundSucceededFor(a))
            : await Host.PublishAsync(ApiTestHost.RefundFailedFor(a));
        Assert.Equal(PaymentEventHandlingResult.Processed, applied);
        var before = await Host.GetSellerOrderAsync(order.SellerOrders[0].Id);
        var paymentBefore = (await Host.GetOrderAsync(order.OrderId)).PaymentStatus;

        var opposite = succeededFirst
            ? await Host.PublishAsync(ApiTestHost.RefundFailedFor(a))
            : await Host.PublishAsync(ApiTestHost.RefundSucceededFor(a));

        Assert.Equal(PaymentEventHandlingResult.Conflict, opposite);
        Assert.Equivalent(before, await Host.GetSellerOrderAsync(order.SellerOrders[0].Id));
        Assert.Equal(paymentBefore, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("payment")]
    [InlineData("order")]
    [InlineData("currency")]
    public async Task OutcomeThatDoesNotMatchTheRequestedRefund_IsAConflict(string field)
    {
        var (order, a, _) = await RejectBothAsync();
        var valid = ApiTestHost.RefundSucceededFor(a);
        var message = field switch
        {
            "amount" => valid with { Amount = valid.Amount + 0.01m },
            "payment" => valid with { PaymentId = Guid.NewGuid() },
            "order" => valid with { OrderId = valid.OrderId + 1 },
            _ => valid with { Currency = "USD" }
        };

        Assert.Equal(PaymentEventHandlingResult.Conflict, await Host.PublishAsync(message));

        Assert.Equal(SellerOrderRefundStatus.Pending, (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundStatus);
        Assert.Equal(OrderPaymentStatus.Paid, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
        Assert.Equal(0, await Host.CountInboxMessagesAsync(message.MessageId));
    }

    [Fact]
    public async Task UnknownRefundId_IsIgnored_AndRecorded()
    {
        var (order, a, _) = await RejectBothAsync();
        var message = ApiTestHost.RefundSucceededFor(a with { RefundId = Guid.NewGuid() });

        Assert.Equal(PaymentEventHandlingResult.StaleIgnored, await Host.PublishAsync(message));

        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
        Assert.Equal(OrderPaymentStatus.Paid, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }

    [Fact]
    public async Task InvalidPayload_IsRejected_WithoutChanges()
    {
        var (order, a, _) = await RejectBothAsync();

        Assert.Equal(
            PaymentEventHandlingResult.InvalidPayload,
            await Host.PublishAsync(ApiTestHost.RefundSucceededFor(a) with { RefundId = Guid.Empty }));
        Assert.Equal(
            PaymentEventHandlingResult.InvalidPayload,
            await Host.PublishAsync(ApiTestHost.RefundFailedFor(a, failureCode: " ")));
        Assert.Equal(
            PaymentEventHandlingResult.InvalidPayload,
            await Host.PublishAsync(ApiTestHost.RefundSucceededFor(a, new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Unspecified))));

        Assert.Equal(SellerOrderRefundStatus.Pending, (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundStatus);
    }

    [Fact]
    public async Task InboxInsertFailure_RollsTheOutcomeBack()
    {
        var (order, a, _) = await RejectBothAsync();
        var message = ApiTestHost.RefundSucceededFor(a);
        Host.Gate.FailNext(SqlCommandGate.InboxInsert, new InvalidOperationException("Database unavailable."));

        await Assert.ThrowsAnyAsync<Exception>(() => Host.PublishAsync(message));

        Assert.Equal(SellerOrderRefundStatus.Pending, (await Host.GetSellerOrderAsync(order.SellerOrders[0].Id)).RefundStatus);
        Assert.Equal(OrderPaymentStatus.Paid, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
        Assert.Equal(0, await Host.CountInboxMessagesAsync(message.MessageId));

        // Redelivered, it applies normally.
        Assert.Equal(PaymentEventHandlingResult.Processed, await Host.PublishAsync(message));
    }

    [Fact]
    public async Task ConcurrentOutcomesOfOneOrder_WaitForTheOrderLock_AndBothCount()
    {
        var (order, a, b) = await RejectBothAsync(7, 3);
        var hold = Host.Gate.HoldAfter(OrderQueryTags.Lock);
        var seen = Host.Gate.SessionsOf(OrderQueryTags.Lock).Length;

        var first = Task.Run(() => Host.PublishAsync(ApiTestHost.RefundSucceededFor(a)));
        Task<PaymentEventHandlingResult>? second = null;

        try
        {
            var firstSession = (await hold.WaitUntilHeldAsync())[0];

            second = Task.Run(() => Host.PublishAsync(ApiTestHost.RefundSucceededFor(b)));
            var secondSession = (await Host.Gate.WaitForSessionsAsync(OrderQueryTags.Lock, seen + 2))[seen + 1];

            await SqlLockWaits.WaitUntilBlockedAsync(Host.ConnectionString, secondSession, firstSession, "LCK_M_U");
            Assert.False(second.IsCompleted);
        }
        finally
        {
            hold.Release();
        }

        Assert.Equal(PaymentEventHandlingResult.Processed, await first);
        Assert.Equal(PaymentEventHandlingResult.Processed, await second!);

        // The second summed after the first committed: nothing was lost.
        Assert.Equal(OrderPaymentStatus.Refunded, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }
}
