using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ProviderClient = ECommerce.PaymentService.Providers.FakePaymentProvider;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Refunds through the real chain: PaymentService's HTTP API → its real
/// provider client (with the merchant key) → the real FakePaymentProvider.
/// Payments are paid first through the provider's checkout and webhook.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundChainTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private const decimal DeclinedAmount = 1.23m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly ProviderFaults _faults = new();
    private RefundTestDatabase _db = null!;
    private FakePaymentProviderFactory _provider = null!;
    private PaymentServiceFactory _payments = null!;
    private HttpClient _client = null!;
    private int _nextOrderId = 100_000; // apart from RefundTestDatabase.SeedPaymentAsync

    public async Task InitializeAsync()
    {
        var connectionString = sqlServer.CreateConnectionString(nameof(RefundChainTests));
        _db = new RefundTestDatabase(connectionString);

        _provider = new FakePaymentProviderFactory(
            _clock,
            () => _payments.Server.CreateHandler(),
            DeclinedAmount);

        _payments = new PaymentServiceFactory(
            connectionString,
            CreateProviderClient(PaymentServiceFactory.ProviderApiKey),
            _clock);

        await _payments.MigrateAsync();
        _client = _payments.CreateInternalClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _payments.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private ProviderClient CreateProviderClient(string apiKey) =>
        new(
            _provider.CreateDefaultClient(new Uri("http://localhost/"), new FaultyHandler(_faults)),
            Options.Create(new FakePaymentProviderOptions { ApiKey = apiKey }),
            NullLogger<ProviderClient>.Instance);

    /// <summary>Creates a payment in PaymentService and pays it on the provider's checkout.</summary>
    private async Task<Payment> PayAsync(decimal amount)
    {
        var paymentId = Guid.NewGuid();

        using var created = await _client.PostAsJsonAsync("api/payments", new
        {
            paymentId,
            orderId = Interlocked.Increment(ref _nextOrderId),
            amount,
            currency = "EUR",
            expiresAtUtc = _clock.GetUtcNow().AddMinutes(30)
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var sessionId = (await _db.ReadPaymentAsync(paymentId)).ProviderPaymentId!;
        var completion = await _provider.UseSessionsAsync(sessions =>
            sessions.CompleteSessionAsync(sessionId, true, CancellationToken.None));
        Assert.Equal(SessionCompletionResult.Completed, completion);

        var payment = await _db.ReadPaymentAsync(paymentId);
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);

        return payment;
    }

    private async Task<(HttpStatusCode Status, RefundDto? Refund, string Body)> RefundAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount)
    {
        using var response = await _client.PostAsJsonAsync(
            $"api/payments/{paymentId}/refunds",
            new { refundId, amount, currency = "EUR" });

        var body = await response.Content.ReadAsStringAsync();
        var refund = response.IsSuccessStatusCode
            ? JsonSerializer.Deserialize<RefundDto>(body, JsonOptions)
            : null;

        return (response.StatusCode, refund, body);
    }

    private IReadOnlyList<ProviderRefund> ProviderRefunds(Payment payment) =>
        _provider.Store.GetRefunds(payment.ProviderPaymentId!);

    [Fact]
    public async Task PartialRefunds_ThroughTheRealProvider_UpToThePaidAmount()
    {
        var payment = await PayAsync(100m);
        var firstId = Guid.NewGuid();

        var first = await RefundAsync(payment.Id, firstId, 30m);
        var repeated = await RefundAsync(payment.Id, firstId, 30m);
        var rest = await RefundAsync(payment.Id, Guid.NewGuid(), 70m);
        var beyond = await RefundAsync(payment.Id, Guid.NewGuid(), 0.01m);

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(RefundStatus.Succeeded, first.Refund!.Status);
        Assert.Equal(HttpStatusCode.OK, repeated.Status);
        Assert.Equal(first.Refund, repeated.Refund);
        Assert.Equal(RefundStatus.Succeeded, rest.Refund!.Status);
        Assert.Equal(HttpStatusCode.Conflict, beyond.Status);
        Assert.Contains("Refund.ExceedsRefundableAmount", beyond.Body);

        // The provider refunded exactly the two accepted refunds, once each.
        var providerRefunds = ProviderRefunds(payment);
        Assert.Equal(2, providerRefunds.Count);
        Assert.All(providerRefunds, refund => Assert.Equal(ProviderRefundStatus.Succeeded, refund.Status));
        Assert.Equal(100m, providerRefunds.Sum(refund => refund.Amount));
        Assert.Equal(firstId, providerRefunds[0].RefundId);

        var stored = await _db.ReadRefundAsync(firstId);
        Assert.Equal(providerRefunds[0].Id, stored!.ProviderRefundId);
        Assert.Equal(PaymentStatus.Succeeded, (await _db.ReadPaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task ProviderDecline_IsStoredAsFailed_AndDoesNotConsumeTheAmount()
    {
        var payment = await PayAsync(100m);
        var declinedId = Guid.NewGuid();

        var declined = await RefundAsync(payment.Id, declinedId, DeclinedAmount);
        var full = await RefundAsync(payment.Id, Guid.NewGuid(), 100m);

        Assert.Equal(HttpStatusCode.Created, declined.Status);
        Assert.Equal(RefundStatus.Failed, declined.Refund!.Status);
        Assert.Equal("Refund.Declined", declined.Refund.FailureCode);
        Assert.Equal(RefundStatus.Succeeded, full.Refund!.Status);
        Assert.Equal(100m, await _db.ReservedAsync(payment.Id));
    }

    [Fact]
    public async Task WrongMerchantKey_IsRejectedByTheProvider_AndTheRefundStaysPending()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();

        var rejected = await _db.UseServiceAsync(
            CreateProviderClient("wrong-merchant-key-wrong-merchant-key"),
            _clock,
            service => service.RequestRefundAsync(payment.Id, refundId, 40m, "EUR"));

        Assert.Equal(RefundStatus.Pending, rejected.Refund!.Status);
        Assert.Empty(ProviderRefunds(payment));

        // With the right key, a repeated request completes the same refund.
        var retry = await RefundAsync(payment.Id, refundId, 40m);

        Assert.Equal(HttpStatusCode.OK, retry.Status);
        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Single(ProviderRefunds(payment));
    }

    [Fact]
    public async Task LostProviderResponse_IsRecovered_WithoutASecondRefund()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();
        _faults.LoseNextResponse();

        var lost = await RefundAsync(payment.Id, refundId, 60m);

        Assert.Equal(HttpStatusCode.Created, lost.Status);
        Assert.Equal(RefundStatus.Pending, lost.Refund!.Status);
        Assert.Single(ProviderRefunds(payment));

        var retry = await RefundAsync(payment.Id, refundId, 60m);

        Assert.Equal(HttpStatusCode.OK, retry.Status);
        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        var providerRefund = Assert.Single(ProviderRefunds(payment));
        Assert.Equal(60m, providerRefund.Amount);
    }

    [Fact]
    public async Task PaymentUnknownToTheProvider_KeepsTheRefundPending()
    {
        // As after a provider restart: the provider lost its sessions.
        var payment = await _db.SeedPaymentAsync(amount: 50m);
        var refundId = Guid.NewGuid();

        var result = await RefundAsync(payment.Id, refundId, 20m);
        var retry = await RefundAsync(payment.Id, refundId, 20m);

        Assert.Equal(HttpStatusCode.Created, result.Status);
        Assert.Equal(RefundStatus.Pending, result.Refund!.Status);
        Assert.Equal(HttpStatusCode.OK, retry.Status);
        Assert.Equal(RefundStatus.Pending, retry.Refund!.Status);
        Assert.Equal(20m, await _db.ReservedAsync(payment.Id));
    }

    private sealed class ProviderFaults
    {
        private int _lose;

        public void LoseNextResponse() => Interlocked.Exchange(ref _lose, 1);

        public bool ShouldLose() => Interlocked.Exchange(ref _lose, 0) == 1;
    }

    /// <summary>Lets the provider process the request, then drops its answer.</summary>
    private sealed class FaultyHandler(ProviderFaults faults) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);

            if (request.RequestUri!.AbsolutePath.EndsWith("/refunds", StringComparison.Ordinal) &&
                faults.ShouldLose())
            {
                response.Dispose();
                throw new HttpRequestException("The connection was reset after the request was sent.");
            }

            return response;
        }
    }
}
