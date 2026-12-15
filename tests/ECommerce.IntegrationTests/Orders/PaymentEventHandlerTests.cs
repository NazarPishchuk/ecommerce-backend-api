using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

public sealed class PaymentEventHandlerTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private static readonly DateTime PaidAt =
        new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private async Task<(ShopFixture Shop, int OrderId, Guid AttemptId)> CreatePendingOrderAsync()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.True(result.IsSuccess);

        return (shop, orderId, result.Value!.PaymentId);
    }

    [Fact]
    public async Task Succeeded_ForCurrentAttempt_MarksOrderPaid()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        var message = ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt);

        var result = await Host.PublishAsync(message);

        Assert.Equal(PaymentEventHandlingResult.Processed, result);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(attemptId, order.PaymentId);
        Assert.Equal(attemptId, order.PaymentAttemptId);
        Assert.Equal(new DateTimeOffset(PaidAt), order.PaidAtUtc);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
    }

    [Fact]
    public async Task Succeeded_DeliveredTwice_IsIdempotent()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        var message = ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt);
        await Host.PublishAsync(message);

        var redelivery = await Host.PublishAsync(message);

        Assert.Equal(PaymentEventHandlingResult.AlreadyProcessed, redelivery);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
    }

    [Fact]
    public async Task Succeeded_SamePaymentUnderNewMessageId_HasNoSideEffects()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt));
        var paid = await Host.GetOrderAsync(orderId);

        var duplicate = ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt);
        var result = await Host.PublishAsync(duplicate);

        Assert.Equal(PaymentEventHandlingResult.AlreadyProcessed, result);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(paid.PaymentStatus, order.PaymentStatus);
        Assert.Equal(paid.PaymentId, order.PaymentId);
        Assert.Equal(paid.PaidAtUtc, order.PaidAtUtc);
        Assert.Equal(paid.Status, order.Status);
    }

    [Fact]
    public async Task Succeeded_ForAnotherPaymentId_IsUnexpectedAndNotApplied()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        var message = ApiTestHost.Succeeded(orderId, Guid.NewGuid(), shop.OrderTotal, PaidAt);

        var result = await Host.PublishAsync(message);

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, result);
        await AssertStillPendingAsync(orderId, attemptId);
        Assert.Equal(0, await Host.CountInboxMessagesAsync(message.MessageId));
    }

    [Fact]
    public async Task Succeeded_WhenNoAttemptWasStarted_IsUnexpectedAndNotApplied()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();

        var result = await Host.PublishAsync(
            ApiTestHost.Succeeded(orderId, Guid.NewGuid(), shop.OrderTotal, PaidAt));

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, result);
        Assert.Equal(OrderPaymentStatus.Unpaid, (await Host.GetOrderAsync(orderId)).PaymentStatus);
    }

    [Fact]
    public async Task Succeeded_WithDifferentAmount_IsNotApplied()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();

        var result = await Host.PublishAsync(
            ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal + 0.01m, PaidAt));

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, result);
        await AssertStillPendingAsync(orderId, attemptId);
    }

    [Fact]
    public async Task Succeeded_WithDifferentCurrency_IsNotApplied()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();

        var result = await Host.PublishAsync(
            ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt, currency: "USD"));

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, result);
        await AssertStillPendingAsync(orderId, attemptId);
    }

    [Fact]
    public async Task Succeeded_ForCancelledOrder_IsUnexpectedAndNotApplied()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var cancel = await Host.RunAsync<ECommerce.Application.Interfaces.IOrderService, ECommerce.Application.Results.Result>(
            service => service.CancelAsync(orderId, shop.CustomerId, CancellationToken.None));
        Assert.True(cancel.IsSuccess);

        var result = await Host.PublishAsync(
            ApiTestHost.Succeeded(orderId, Guid.NewGuid(), shop.OrderTotal, PaidAt));

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, result);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentId);
    }

    [Fact]
    public async Task Succeeded_ForAnotherPaymentAfterPaid_IsUnexpected()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt));

        var result = await Host.PublishAsync(
            ApiTestHost.Succeeded(orderId, Guid.NewGuid(), shop.OrderTotal, PaidAt));

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, result);
        Assert.Equal(attemptId, (await Host.GetOrderAsync(orderId)).PaymentId);
    }

    [Fact]
    public async Task Failed_ForCurrentAttempt_ReturnsOrderToUnpaid()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        var message = ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal);

        var result = await Host.PublishAsync(message);

        Assert.Equal(PaymentEventHandlingResult.Processed, result);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
    }

    [Fact]
    public async Task Failed_ForStaleAttempt_DoesNotTouchCurrentAttempt()
    {
        var (shop, orderId, firstAttempt) = await CreatePendingOrderAsync();
        await Host.PublishAsync(ApiTestHost.Failed(orderId, firstAttempt, shop.OrderTotal));
        var secondAttempt = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;

        var late = ApiTestHost.Failed(orderId, firstAttempt, shop.OrderTotal);
        var result = await Host.PublishAsync(late);

        Assert.Equal(PaymentEventHandlingResult.StaleIgnored, result);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(late.MessageId));
        await AssertStillPendingAsync(orderId, secondAttempt);
    }

    [Fact]
    public async Task Failed_AfterReservationExpired_ReturnsToUnpaidButPayStaysBlocked()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        Host.Clock.Advance(TimeSpan.FromHours(1));

        var result = await Host.PublishAsync(ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal));

        Assert.Equal(PaymentEventHandlingResult.Processed, result);
        Assert.Equal(OrderPaymentStatus.Unpaid, (await Host.GetOrderAsync(orderId)).PaymentStatus);

        var pay = await Host.PayAsync(orderId, shop.CustomerId);
        Assert.Equal("Order.ReservationExpired", pay.Error!.Code);
    }

    [Fact]
    public async Task Failed_ForThePaymentThatSucceeded_IsConflict()
    {
        var (shop, orderId, attemptId) = await CreatePendingOrderAsync();
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal, PaidAt));

        var result = await Host.PublishAsync(ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal));

        Assert.Equal(PaymentEventHandlingResult.Conflict, result);
        Assert.Equal(OrderPaymentStatus.Paid, (await Host.GetOrderAsync(orderId)).PaymentStatus);
    }

    private async Task AssertStillPendingAsync(int orderId, Guid attemptId)
    {
        var order = await Host.GetOrderAsync(orderId);

        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(attemptId, order.PaymentAttemptId);
        Assert.Null(order.PaymentId);
        Assert.Null(order.PaidAtUtc);
    }
}
