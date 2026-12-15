using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.IntegrationTests.Infrastructure;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Expiry cancellation racing the other transitions of an order. Every
/// operation runs in its own scope and transaction; the assertions check
/// the final database state for each allowed winner.
/// </summary>
public sealed class OrderExpirationConcurrencyTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const int Iterations = 10;

    private TimeSpan Grace => Host.Reservation.PaymentPendingGracePeriod;

    private async Task<DateTimeOffset> DeadlineOfAsync(int orderId) =>
        (await Host.GetOrderAsync(orderId)).ReservationExpiresAtUtc;

    private int GatewayCallsFor(int orderId) =>
        Gateway.Requests.Count(request => request.OrderId == orderId);

    [Fact]
    public async Task ExpiryAndManualCancel_CancelOnceAndReturnTheStockOnce()
    {
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
            var deadline = await DeadlineOfAsync(orderId);

            var expiryTask = Task.Run(() => Host.CancelExpiredAsync(orderId, deadline));
            var manualTask = Task.Run(() => Host.CancelAsync(orderId, shop.CustomerId));
            var expiry = await expiryTask;
            var manual = await manualTask;

            Assert.True(
                expiry.IsSuccess ^ manual.IsSuccess,
                $"Iteration {iteration}: expiry {expiry.IsSuccess}, manual {manual.IsSuccess}.");
            var loser = expiry.IsSuccess ? manual.Error! : expiry.Error!;
            Assert.Equal("Order.CancelNotAllowed", loser.Code);
            var order = await Host.GetOrderAsync(orderId);
            Assert.Equal(OrderStatus.Cancelled, order.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
            Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
        }
    }

    [Fact]
    public async Task ExpiryAndPay_WithinTheGracePeriod_EitherPaymentStartsOrTheOrderIsCancelled()
    {
        // /pay runs on the host clock, before the deadline; the expiry run
        // sees the deadline passed, but not the end of the grace period.
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
            var deadline = await DeadlineOfAsync(orderId);

            var payTask = Task.Run(() => Host.PayAsync(orderId, shop.CustomerId));
            var expiryTask = Task.Run(() => Host.CancelExpiredAsync(orderId, deadline));
            var pay = await payTask;
            var expiry = await expiryTask;

            Assert.True(
                pay.IsSuccess ^ expiry.IsSuccess,
                $"Iteration {iteration}: pay {pay.IsSuccess}, expiry {expiry.IsSuccess}.");
            var order = await Host.GetOrderAsync(orderId);
            var stock = await Host.GetProductQuantityAsync(shop.ProductId);

            if (pay.IsSuccess)
            {
                Assert.Equal("Order.CancelNotAllowed", expiry.Error!.Code);
                Assert.Equal(OrderStatus.Pending, order.Status);
                Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
                Assert.Equal(pay.Value!.PaymentId, order.PaymentAttemptId);
                Assert.Equal(6, stock);
                var request = Assert.Single(Gateway.Requests, r => r.OrderId == orderId);
                Assert.Equal(order.PaymentAttemptId, request.PaymentId);
            }
            else
            {
                Assert.Equal(ErrorType.Conflict, pay.Error!.Type);
                Assert.Equal(OrderStatus.Cancelled, order.Status);
                Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
                Assert.Null(order.PaymentAttemptId);
                Assert.Equal(10, stock);
                Assert.Equal(0, GatewayCallsFor(orderId));
            }
        }
    }

    [Fact]
    public async Task ExpiryAndPay_AfterTheGracePeriod_AlwaysCancelAndReturnTheStockOnce()
    {
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
            var deadline = await DeadlineOfAsync(orderId);

            var payTask = Task.Run(() => Host.PayAsync(orderId, shop.CustomerId));
            var expiryTask = Task.Run(() => Host.CancelExpiredAsync(orderId, deadline + Grace));
            var pay = await payTask;
            var expiry = await expiryTask;

            // Claim then cancel is a valid sequence; cancel then claim is not
            // possible. Either way the expiry run cancels.
            Assert.True(expiry.IsSuccess, $"Iteration {iteration}: {expiry.Error?.Code}");
            var order = await Host.GetOrderAsync(orderId);
            Assert.Equal(OrderStatus.Cancelled, order.Status);
            Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));

            if (pay.IsSuccess)
            {
                Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
                Assert.Equal(pay.Value!.PaymentId, order.PaymentAttemptId);
                var request = Assert.Single(Gateway.Requests, r => r.OrderId == orderId);
                Assert.Equal(order.PaymentAttemptId, request.PaymentId);
                Assert.Equal(deadline, request.ExpiresAtUtc);
            }
            else
            {
                Assert.Equal(ErrorType.Conflict, pay.Error!.Type);
                Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
                Assert.Null(order.PaymentAttemptId);
                Assert.Equal(0, GatewayCallsFor(orderId));
            }
        }
    }

    [Fact]
    public async Task ExpiryAndPaymentSucceeded_EitherPaidOrCancelledWithTheSuccessDeadLettered()
    {
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
            var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
            var deadline = await DeadlineOfAsync(orderId);
            var message = ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal);

            var eventTask = Task.Run(() => Host.PublishAsync(message));
            var expiryTask = Task.Run(() => Host.CancelExpiredAsync(orderId, deadline + Grace));
            var handled = await eventTask;
            var expiry = await expiryTask;

            var order = await Host.GetOrderAsync(orderId);
            var stock = await Host.GetProductQuantityAsync(shop.ProductId);
            var inbox = await Host.CountInboxMessagesAsync(message.MessageId);

            if (handled == PaymentEventHandlingResult.Processed)
            {
                Assert.Equal("Order.CancelNotAllowed", expiry.Error!.Code);
                Assert.Equal(OrderStatus.Pending, order.Status);
                Assert.Equal(OrderPaymentStatus.Paid, order.PaymentStatus);
                Assert.Equal(6, stock);
                Assert.Equal(1, inbox);
            }
            else
            {
                Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, handled);
                Assert.True(expiry.IsSuccess);
                Assert.Equal(OrderStatus.Cancelled, order.Status);
                Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
                Assert.Equal(attemptId, order.PaymentAttemptId);
                Assert.Equal(10, stock);
                Assert.Equal(0, inbox);
            }
        }
    }

    [Fact]
    public async Task ExpiryAndPaymentFailed_EndCancelledAndUnpaid()
    {
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
            var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
            var deadline = await DeadlineOfAsync(orderId);
            var message = ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal);

            var eventTask = Task.Run(() => Host.PublishAsync(message));
            var expiryTask = Task.Run(() => Host.CancelExpiredAsync(orderId, deadline + Grace));
            var handled = await eventTask;
            await expiryTask;
            // Whichever ran first, the next expiry run finds nothing left.
            await Host.CancelExpiredAsync(orderId, deadline + Grace);

            Assert.Equal(PaymentEventHandlingResult.Processed, handled);
            var order = await Host.GetOrderAsync(orderId);
            Assert.Equal(OrderStatus.Cancelled, order.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
            Assert.Null(order.PaymentAttemptId);
            Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
            Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
        }
    }

    [Fact]
    public async Task PaymentSucceeded_AfterExpiryCancellation_IsUnexpectedAndNotRecorded()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        var deadline = await DeadlineOfAsync(orderId);
        Assert.True((await Host.CancelExpiredAsync(orderId, deadline + Grace)).IsSuccess);
        var message = ApiTestHost.Succeeded(orderId, attemptId, shop.OrderTotal);

        var handled = await Host.PublishAsync(message);

        Assert.Equal(PaymentEventHandlingResult.UnexpectedPaymentSucceeded, handled);
        Assert.Equal(0, await Host.CountInboxMessagesAsync(message.MessageId));
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.Null(order.PaymentId);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }

    [Fact]
    public async Task PaymentFailed_AfterExpiryCancellation_ReleasesTheAttempt()
    {
        var (shop, orderId) = await Host.CreateOrderAsync(stock: 10, cartQuantity: 4);
        var attemptId = (await Host.PayAsync(orderId, shop.CustomerId)).Value!.PaymentId;
        var deadline = await DeadlineOfAsync(orderId);
        Assert.True((await Host.CancelExpiredAsync(orderId, deadline + Grace)).IsSuccess);
        var message = ApiTestHost.Failed(orderId, attemptId, shop.OrderTotal);

        var handled = await Host.PublishAsync(message);
        var redelivered = await Host.PublishAsync(message);

        Assert.Equal(PaymentEventHandlingResult.Processed, handled);
        Assert.Equal(PaymentEventHandlingResult.AlreadyProcessed, redelivered);
        Assert.Equal(1, await Host.CountInboxMessagesAsync(message.MessageId));
        var order = await Host.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
        Assert.Equal(10, await Host.GetProductQuantityAsync(shop.ProductId));
    }
}
