using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Enums;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ProviderClient = ECommerce.PaymentService.Providers.FakePaymentProvider;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// The whole payment chain in-process: the Api's order services with the
/// real <see cref="PaymentServiceClient"/> → PaymentService → the real
/// FakePaymentProvider, whose webhooks go back to PaymentService. Each
/// service has its own clock, so a request that crosses the deadline in
/// flight can be reproduced exactly.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentChainTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly FakeTimeProvider _paymentClock = new(DateTimeOffset.UtcNow.AddHours(-1));
    private readonly FakeTimeProvider _providerClock = new(DateTimeOffset.UtcNow.AddHours(-1));
    private readonly WebhookFaults _webhookFaults = new();

    private PaymentServiceFactory _payments = null!;
    private FakePaymentProviderFactory _provider = null!;
    private ApiTestHost _api = null!;

    public async Task InitializeAsync()
    {
        _provider = new FakePaymentProviderFactory(
            sqlServer.CreateConnectionString("PaymentChainProvider"),
            _providerClock,
            () => new FaultyHandler(_webhookFaults)
            {
                InnerHandler = _payments.Server.CreateHandler()
            });

        _payments = new PaymentServiceFactory(
            sqlServer.CreateConnectionString("PaymentChainPayments"),
            CreateProviderClient(),
            _paymentClock);

        await _payments.MigrateAsync();

        _api = await ApiTestHost.CreateAsync(
            sqlServer.CreateConnectionString("PaymentChainOrders"),
            services => services.AddScoped<IPaymentGateway>(_ => CreateGatewayClient()));
    }

    public async Task DisposeAsync()
    {
        await _api.DisposeAsync();
        await _payments.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private ProviderClient CreateProviderClient() =>
        new(
            _provider.CreateClient(),
            Options.Create(new FakePaymentProviderOptions { ApiKey = PaymentServiceFactory.ProviderApiKey }),
            NullLogger<ProviderClient>.Instance);

    private PaymentServiceClient CreateGatewayClient() =>
        new(_payments.CreateInternalClient(), NullLogger<PaymentServiceClient>.Instance);

    /// <summary>Creates an order and sets every service's clock to the Api's.</summary>
    private async Task<(ShopFixture Shop, int OrderId, DateTimeOffset Deadline)> CreateOrderAsync()
    {
        var (shop, orderId) = await _api.CreateOrderAsync();
        var now = _api.Clock.GetUtcNow();
        _paymentClock.SetUtcNow(now);
        _providerClock.SetUtcNow(now);

        var order = await _api.GetOrderAsync(orderId);

        return (shop, orderId, order.ReservationExpiresAtUtc);
    }

    private async Task<Payment> ReadPaymentAsync(Guid paymentId)
    {
        await using var scope = _payments.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<PaymentDbContext>()
            .Payments.AsNoTracking()
            .SingleAsync(payment => payment.Id == paymentId);
    }

    private async Task<List<(string Type, string Payload)>> ReadOutboxAsync(Guid paymentId)
    {
        await using var scope = _payments.Services.CreateAsyncScope();
        var id = paymentId.ToString();

        var messages = await scope.ServiceProvider.GetRequiredService<PaymentDbContext>()
            .OutboxMessages.AsNoTracking()
            .Where(message => message.Payload.Contains(id))
            .OrderBy(message => message.OccurredAtUtc)
            .Select(message => new { message.Type, message.Payload })
            .ToListAsync();

        return messages.Select(message => (message.Type, message.Payload)).ToList();
    }

    private Task<SessionCompletionResult> CompleteAsync(string sessionId, bool succeeded) =>
        _provider.UseSessionsAsync(sessions =>
            sessions.CompleteSessionAsync(sessionId, succeeded, CancellationToken.None));

    /// <summary>Opens the checkout page and submits one of its forms, like a browser.</summary>
    private async Task<HttpResponseMessage> SubmitCheckoutAsync(string sessionId, string handler)
    {
        using var browser = _provider.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var page = await browser.GetStringAsync($"pay/{sessionId}");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(token.Success, page);

        return await browser.PostAsync(
            $"pay/{sessionId}?handler={handler}",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token.Groups[1].Value
            }));
    }

    private static string OrderUrl(int orderId) =>
        $"{PaymentServiceFactory.StorefrontUrl}/orders/{orderId}";

    [Fact]
    public async Task Pay_StoresTheReturnUrlOfTheOrder_AndRepeatedRequestsKeepIt()
    {
        var (shop, orderId, _) = await CreateOrderAsync();

        var first = await _api.PayAsync(orderId, shop.CustomerId);
        var repeat = await _api.PayAsync(orderId, shop.CustomerId);

        Assert.True(first.IsSuccess, first.Error?.Code);
        Assert.Equal(first.Value!.PaymentUrl, repeat.Value!.PaymentUrl);
        var payment = await ReadPaymentAsync(first.Value.PaymentId);
        var sessionId = payment.ProviderPaymentId!;
        Assert.Equal(OrderUrl(orderId), (await _provider.Database.ReadSessionAsync(sessionId)).ReturnUrl);

        // Repeated at the provider itself, another return URL is neither a
        // mismatch nor stored.
        var existing = await CreateProviderClient().CreatePaymentAsync(
            payment.Id,
            payment.Amount,
            payment.Currency,
            payment.ExpiresAtUtc,
            "http://elsewhere.test/");

        Assert.Equal(sessionId, Assert.IsType<PaymentProviderResult.SessionCreated>(existing).ProviderPaymentId);
        Assert.Equal(OrderUrl(orderId), (await _provider.Database.ReadSessionAsync(sessionId)).ReturnUrl);
    }

    [Theory]
    [InlineData("Succeed", PaymentStatus.Succeeded)]
    [InlineData("Fail", PaymentStatus.Failed)]
    public async Task Checkout_DeliveredResult_RedirectsToTheOrder(string handler, PaymentStatus expected)
    {
        var (shop, orderId, _) = await CreateOrderAsync();
        var pay = await _api.PayAsync(orderId, shop.CustomerId);
        var payment = await ReadPaymentAsync(pay.Value!.PaymentId);

        using var response = await SubmitCheckoutAsync(payment.ProviderPaymentId!, handler);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(OrderUrl(orderId), response.Headers.Location?.OriginalString);
        Assert.Equal(expected, (await ReadPaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task Checkout_UndeliveredWebhook_StaysOnThePageWithRetryAndALinkBack()
    {
        var (shop, orderId, _) = await CreateOrderAsync();
        var pay = await _api.PayAsync(orderId, shop.CustomerId);
        var payment = await ReadPaymentAsync(pay.Value!.PaymentId);
        _webhookFaults.FailNext(1);

        using var response = await SubmitCheckoutAsync(payment.ProviderPaymentId!, "Succeed");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Null(response.Headers.Location);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("handler=RetryWebhook", page);
        Assert.Contains($"href=\"{OrderUrl(orderId)}\"", page);
        Assert.Equal(PaymentStatus.Pending, (await ReadPaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task Pay_UsesTheOrderDeadlineInAllThreeServices()
    {
        var (shop, orderId, deadline) = await CreateOrderAsync();

        var result = await _api.PayAsync(orderId, shop.CustomerId);

        Assert.True(result.IsSuccess, result.Error?.Code);
        var payment = await ReadPaymentAsync(result.Value!.PaymentId);
        var session = await _provider.Database.ReadSessionAsync(payment.ProviderPaymentId!);

        Assert.Equal(deadline, payment.ExpiresAtUtc);
        Assert.Equal(deadline, session.ExpiresAtUtc);
        Assert.Equal(payment.Id, session.PaymentId);
        Assert.EndsWith(session.Id, result.Value.PaymentUrl);
    }

    [Fact]
    public async Task Pay_ProviderReceivesTheRequestAfterTheDeadline_NoSessionAndNothingIsFailed()
    {
        var (shop, orderId, deadline) = await CreateOrderAsync();

        // PaymentService still sees time before the deadline; the provider
        // already sees the deadline when the request arrives.
        _paymentClock.SetUtcNow(deadline.AddSeconds(-1));
        _providerClock.SetUtcNow(deadline);

        var result = await _api.PayAsync(orderId, shop.CustomerId);

        Assert.True(result.IsFailure);
        Assert.Equal("Order.ReservationExpired", result.Error!.Code);

        var order = await _api.GetOrderAsync(orderId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);

        var payment = await ReadPaymentAsync(order.PaymentAttemptId!.Value);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Null(payment.ProviderPaymentId);
        Assert.Null(payment.PaymentUrl);
        Assert.Empty(await ReadOutboxAsync(payment.Id));

        // The provider holds no session for the payment.
        Assert.Equal(0, await _provider.Database.CountSessionsAsync(payment.Id));
    }

    [Fact]
    public async Task Succeed_AfterTheDeadlineOnASessionCreatedInTime_FailsEverywhere()
    {
        // A slow answer may hand the URL out late: paying after the deadline
        // must still be impossible.
        var (shop, orderId, deadline) = await CreateOrderAsync();
        var pay = await _api.PayAsync(orderId, shop.CustomerId);
        var payment = await ReadPaymentAsync(pay.Value!.PaymentId);
        _providerClock.SetUtcNow(deadline);

        var completion = await CompleteAsync(payment.ProviderPaymentId!, succeeded: true);

        Assert.Equal(SessionCompletionResult.Expired, completion);
        Assert.Equal(PaymentStatus.Failed, (await ReadPaymentAsync(payment.Id)).Status);

        var outbox = Assert.Single(await ReadOutboxAsync(payment.Id));
        Assert.Equal(nameof(PaymentFailed), outbox.Type);

        // Deliver the event to the Api as the consumer would.
        var handled = await _api.PublishAsync(JsonSerializer.Deserialize<PaymentFailed>(outbox.Payload)!);
        Assert.Equal(PaymentEventHandlingResult.Processed, handled);

        var order = await _api.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Null(order.PaymentAttemptId);
        Assert.Null(order.PaymentId);
    }

    [Fact]
    public async Task WebhookDeliveryFailure_IsRecoveredByRetry_AndTheTerminalOutcomeNeverChanges()
    {
        var (shop, orderId, deadline) = await CreateOrderAsync();
        var pay = await _api.PayAsync(orderId, shop.CustomerId);
        var payment = await ReadPaymentAsync(pay.Value!.PaymentId);
        var sessionId = payment.ProviderPaymentId!;

        _webhookFaults.FailNext(1);
        await Assert.ThrowsAsync<HttpRequestException>(() => CompleteAsync(sessionId, succeeded: true));

        Assert.Equal(FakePaymentStatus.Succeeded, (await _provider.Database.ReadSessionAsync(sessionId)).Status);
        Assert.Equal(PaymentStatus.Pending, (await ReadPaymentAsync(payment.Id)).Status);

        // The retry button resends the stored success, also after the deadline.
        _providerClock.SetUtcNow(deadline.AddMinutes(5));
        _paymentClock.SetUtcNow(deadline.AddMinutes(5));

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, await CompleteAsync(sessionId, succeeded: true));
        Assert.Equal(SessionCompletionResult.AlreadyCompleted, await CompleteAsync(sessionId, succeeded: true));
        Assert.Equal(SessionCompletionResult.Conflict, await CompleteAsync(sessionId, succeeded: false));

        var stored = await ReadPaymentAsync(payment.Id);
        Assert.Equal(PaymentStatus.Succeeded, stored.Status);
        Assert.NotNull(stored.PaidAt);
        var outbox = Assert.Single(await ReadOutboxAsync(payment.Id));
        Assert.Equal(nameof(PaymentSucceeded), outbox.Type);

        // Repeating the creation request after the deadline returns the
        // success; it neither creates a session nor changes the payment.
        var repeat = await CreateGatewayClient().CreatePaymentAsync(
            new PaymentGatewayRequest(payment.Id, orderId, payment.Amount, "EUR", deadline),
            CancellationToken.None);

        Assert.IsType<PaymentGatewayResult.AttemptSucceeded>(repeat);
        Assert.Equal(PaymentStatus.Succeeded, (await ReadPaymentAsync(payment.Id)).Status);
        Assert.Equal(FakePaymentStatus.Succeeded, (await _provider.Database.ReadSessionAsync(sessionId)).Status);
    }

    private sealed class WebhookFaults
    {
        private int _failuresLeft;

        public void FailNext(int count) => _failuresLeft = count;

        public bool ShouldFail() => Interlocked.Decrement(ref _failuresLeft) >= 0;
    }

    private sealed class FaultyHandler(WebhookFaults faults) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (faults.ShouldFail())
                throw new HttpRequestException("PaymentService is unavailable.");

            return base.SendAsync(request, cancellationToken);
        }
    }
}
