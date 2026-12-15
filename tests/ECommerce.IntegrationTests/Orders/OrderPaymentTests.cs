using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

public sealed class OrderPaymentTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    [Fact]
    public async Task Pay_FromUnpaid_StoresAttemptBeforeCallingGatewayWithIt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        OrderPaymentStatus? statusSeenByGateway = null;
        Guid? attemptSeenByGateway = null;

        Gateway.Responder = async request =>
        {
            var order = await Host.GetOrderAsync(orderId);
            statusSeenByGateway = order.PaymentStatus;
            attemptSeenByGateway = order.PaymentAttemptId;

            return new PaymentGatewayResult.Pending(
                request.PaymentId,
                FakePaymentGateway.PaymentUrlFor(request.PaymentId));
        };

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(Gateway.Requests);
        Assert.Equal(OrderPaymentStatus.PaymentPending, statusSeenByGateway);
        Assert.Equal(request.PaymentId, attemptSeenByGateway);
        Assert.Equal(orderId, request.OrderId);
        Assert.Equal(shop.OrderTotal, request.Amount);
        Assert.Equal("EUR", request.Currency);
        Assert.Equal(request.PaymentId, result.Value!.PaymentId);
        Assert.Equal(FakePaymentGateway.PaymentUrlFor(request.PaymentId), result.Value.PaymentUrl);
    }

    [Fact]
    public async Task Pay_Repeated_ReusesTheSamePaymentAttempt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();

        var first = await Host.PayAsync(orderId, shop.CustomerId);
        var second = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(first.Value!.PaymentId, second.Value!.PaymentId);
        Assert.Equal(2, Gateway.Requests.Count);
        Assert.All(Gateway.Requests, r => Assert.Equal(first.Value.PaymentId, r.PaymentId));

        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(first.Value.PaymentId, order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_Concurrent_ClaimsOneAttemptAndEveryCallUsesIt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => Host.PayAsync(orderId, shop.CustomerId))));

        var order = await Host.GetOrderAsync(orderId);

        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.NotNull(order.PaymentAttemptId);
        Assert.All(results, result => Assert.True(result.IsSuccess, result.Error?.Code));
        Assert.All(results, result => Assert.Equal(order.PaymentAttemptId, result.Value!.PaymentId));
        Assert.Equal(
            [order.PaymentAttemptId!.Value],
            Gateway.Requests.Select(r => r.PaymentId).Distinct());
    }

    [Fact]
    public async Task Pay_TransportFailure_KeepsPaymentPendingAndRetryUsesSameAttempt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(new PaymentGatewayResult.TransportFailure("Request timed out."));

        var first = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal(ErrorType.Unavailable, first.Error!.Type);
        var afterTimeout = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, afterTimeout.PaymentStatus);

        Gateway.Reset();
        var retry = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.True(retry.IsSuccess);
        Assert.Equal(afterTimeout.PaymentAttemptId, retry.Value!.PaymentId);
        Assert.Equal(afterTimeout.PaymentAttemptId, Assert.Single(Gateway.Requests).PaymentId);
    }

    [Fact]
    public async Task Pay_Rejected_KeepsPaymentPending()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(new PaymentGatewayResult.Rejected("Payment.ParametersMismatch"));

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal(ErrorType.Failure, result.Error!.Type);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(Gateway.Requests[0].PaymentId, order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_AttemptAlreadySucceeded_KeepsPaymentPendingUntilTheEvent()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(request => new PaymentGatewayResult.AttemptSucceeded(request.PaymentId));

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal("Payment.Completing", result.Error!.Code);
        Assert.Equal(OrderPaymentStatus.PaymentPending, (await Host.GetOrderAsync(orderId)).PaymentStatus);
    }

    [Fact]
    public async Task Pay_PendingResultForAnotherPaymentId_IsTreatedAsUnknown()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(_ => new PaymentGatewayResult.Pending(Guid.NewGuid(), "https://pay.test/other"));

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal(ErrorType.Unavailable, result.Error!.Type);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(Gateway.Requests[0].PaymentId, order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_AttemptFailed_ReleasesTheAttemptAndLaterFailedEventIsIgnored()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(request => new PaymentGatewayResult.AttemptFailed(request.PaymentId));

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal("Payment.AttemptFailed", result.Error!.Code);
        var attemptId = Gateway.Requests[0].PaymentId;
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);

        var lateEvent = ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal);
        var handled = await Host.PublishAsync(lateEvent);

        Assert.Equal(PaymentEventHandlingResult.StaleIgnored, handled);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(lateEvent.MessageId));
        Assert.Equal(OrderPaymentStatus.Unpaid, (await Host.GetOrderAsync(orderId)).PaymentStatus);
    }

    [Fact]
    public async Task Pay_AfterAttemptFailed_StartsANewAttempt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(request => new PaymentGatewayResult.AttemptFailed(request.PaymentId));
        await Host.PayAsync(orderId, shop.CustomerId);
        var failedAttempt = Gateway.Requests[0].PaymentId;

        Gateway.Reset();
        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.True(result.IsSuccess);
        Assert.NotEqual(failedAttempt, result.Value!.PaymentId);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(result.Value.PaymentId, order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_AttemptFailedConcurrentWithFailedEvent_EndsUnpaidWithOneTransition()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var started = await Host.PayAsync(orderId, shop.CustomerId);
        var attemptId = started.Value!.PaymentId;
        Gateway.RespondWith(request => new PaymentGatewayResult.AttemptFailed(request.PaymentId));

        var failedEvent = ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal);
        var payTask = Task.Run(() => Host.PayAsync(orderId, shop.CustomerId));
        var eventTask = Task.Run(() => Host.PublishAsync(failedEvent));

        var payResult = await payTask;
        var eventResult = await eventTask;

        Assert.Equal("Payment.AttemptFailed", payResult.Error!.Code);
        Assert.Contains(
            eventResult,
            new[] { PaymentEventHandlingResult.Processed, PaymentEventHandlingResult.StaleIgnored });
        Assert.Equal(1, await Host.CountInboxMessagesAsync(failedEvent.MessageId));

        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_TwoConcurrentAttemptFailedAnswers_EndUnpaid()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        await Host.PayAsync(orderId, shop.CustomerId);
        Gateway.RespondWith(request => new PaymentGatewayResult.AttemptFailed(request.PaymentId));

        var results = await Task.WhenAll(
            Task.Run(() => Host.PayAsync(orderId, shop.CustomerId)),
            Task.Run(() => Host.PayAsync(orderId, shop.CustomerId)));

        // A request that read the order after the release starts a new
        // attempt, which the fake also reports as failed.
        Assert.All(results, r => Assert.Equal("Payment.AttemptFailed", r.Error!.Code));
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
    }

    [Fact]
    public async Task MarkAttemptFailed_Concurrent_ExactlyOneTransitionSucceeds()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;

        var transitions = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
                Host.RunAsync<IOrderRepository, bool>(repository =>
                    repository.TryMarkPaymentAttemptFailedAsync(
                        orderId,
                        attemptId,
                        CancellationToken.None)))));

        Assert.Single(transitions, applied => applied);
        Assert.Equal(OrderPaymentStatus.Unpaid, (await Host.GetOrderAsync(orderId)).PaymentStatus);
    }

    [Fact]
    public async Task Pay_FirstCallAfterReservationExpired_IsRejectedWithoutClaim()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Host.Clock.Advance(TimeSpan.FromMinutes(30));

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal("Order.ReservationExpired", result.Error!.Code);
        Assert.Equal(ErrorType.Conflict, result.Error.Type);
        Assert.Empty(Gateway.Requests);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_RetryAfterReservationExpired_IsRejectedWithoutCallingGateway()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var started = await Host.PayAsync(orderId, shop.CustomerId);
        Gateway.Reset();
        Host.Clock.Advance(TimeSpan.FromMinutes(31));

        var retry = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal("Order.ReservationExpired", retry.Error!.Code);
        Assert.Empty(Gateway.Requests);
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(started.Value!.PaymentId, order.PaymentAttemptId);
    }

    [Fact]
    public async Task Pay_PaidOrder_IsRejected()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        await Host.PublishAsync(ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal));
        Gateway.Reset();

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal("Order.AlreadyPaid", result.Error!.Code);
        Assert.Empty(Gateway.Requests);
    }

    [Fact]
    public async Task Pay_OrderOfAnotherUser_IsNotFound()
    {
        var (_, orderId) = await Host.CreateOrderAsync();

        var result = await Host.PayAsync(orderId, Guid.NewGuid().ToString());

        Assert.Equal(ErrorType.NotFound, result.Error!.Type);
        Assert.Equal(OrderPaymentStatus.Unpaid, (await Host.GetOrderAsync(orderId)).PaymentStatus);
    }

    [Fact]
    public async Task Pay_SendsTheReservationDeadline_AndRetriesNeverExtendIt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        var order = await Host.GetOrderAsync(orderId);

        await Host.PayAsync(orderId, shop.CustomerId);
        Host.Clock.Advance(TimeSpan.FromMinutes(10));
        await Host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal(2, Gateway.Requests.Count);
        Assert.All(Gateway.Requests, request =>
            Assert.Equal(order.ReservationExpiresAtUtc, request.ExpiresAtUtc));
        Assert.Equal(
            order.ReservationExpiresAtUtc,
            (await Host.GetOrderAsync(orderId)).ReservationExpiresAtUtc);
    }

    [Fact]
    public async Task Pay_GatewayReportsExpired_IsReservationExpiredAndKeepsTheAttempt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync();
        Gateway.RespondWith(new PaymentGatewayResult.Expired());

        var result = await Host.PayAsync(orderId, shop.CustomerId);

        Assert.True(result.IsFailure);
        Assert.Equal("Order.ReservationExpired", result.Error!.Code);
        Assert.Equal(ErrorType.Conflict, result.Error.Type);

        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Equal(Assert.Single(Gateway.Requests).PaymentId, order.PaymentAttemptId);
    }
}
