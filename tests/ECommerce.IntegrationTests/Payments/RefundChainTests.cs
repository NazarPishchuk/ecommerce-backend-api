using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.Contracts.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ProviderClient = ECommerce.PaymentService.Providers.FakePaymentProvider;
using RefundRequestStatus = ECommerce.PaymentService.Services.RefundRequestStatus;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Refunds through the real chain: PaymentService's refund service (as
/// resolved from its DI container) → its real provider client (with the
/// merchant key) → the real FakePaymentProvider.
/// Payments are paid first through the provider's checkout and webhook.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundChainTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private const decimal DeclinedAmount = 1.23m;

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly ProviderFaults _faults = new();
    private RefundTestDatabase _db = null!;
    private string _providerConnectionString = null!;
    private FakePaymentProviderFactory _provider = null!;
    private PaymentServiceFactory _payments = null!;
    private HttpClient _client = null!;
    private int _nextOrderId = 100_000; // apart from RefundTestDatabase.SeedPaymentAsync

    public async Task InitializeAsync()
    {
        var connectionString = sqlServer.CreateConnectionString(nameof(RefundChainTests));
        _db = new RefundTestDatabase(connectionString);

        _providerConnectionString = sqlServer.CreateConnectionString("RefundChainProvider");
        _provider = CreateProvider();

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

    private FakePaymentProviderFactory CreateProvider() =>
        new(_providerConnectionString,
            _clock,
            () => _payments.Server.CreateHandler(),
            DeclinedAmount);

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

    /// <summary>
    /// Requests a refund through PaymentService's own refund service (the
    /// path the refund command consumer uses), with the real provider client.
    /// </summary>
    private async Task<RefundRequestResult> RefundAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount)
    {
        await using var scope = _payments.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<IRefundService>()
            .RequestRefundAsync(paymentId, refundId, amount, "EUR");
    }

    /// <summary>
    /// Delivers a <c>refund.requested</c> command to PaymentService's own
    /// handler (as resolved from its DI container), like the consumer does.
    /// </summary>
    private async Task<RefundCommandDisposition> HandleCommandAsync(
        Payment payment,
        Guid refundId,
        decimal amount)
    {
        var command = new RefundRequested(
            Guid.NewGuid(), refundId, payment.Id, payment.OrderId, amount, "EUR", DateTime.UtcNow);

        await using var scope = _payments.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<RefundRequestedHandler>()
            .HandleAsync(
                command.MessageId.ToString(),
                nameof(RefundRequested),
                JsonSerializer.SerializeToUtf8Bytes(command),
                CancellationToken.None);
    }

    private Task<List<ProviderRefund>> ProviderRefundsAsync(Payment payment) =>
        _provider.Database.ReadRefundsAsync(payment.ProviderPaymentId!);

    [Fact]
    public async Task PartialRefunds_ThroughTheRealProvider_UpToThePaidAmount()
    {
        var payment = await PayAsync(100m);
        var firstId = Guid.NewGuid();

        var first = await RefundAsync(payment.Id, firstId, 30m);
        var repeated = await RefundAsync(payment.Id, firstId, 30m);
        var rest = await RefundAsync(payment.Id, Guid.NewGuid(), 70m);
        var beyond = await RefundAsync(payment.Id, Guid.NewGuid(), 0.01m);

        Assert.Equal(RefundRequestStatus.Created, first.Status);
        Assert.Equal(RefundStatus.Succeeded, first.Refund!.Status);
        Assert.Equal(RefundRequestStatus.Existing, repeated.Status);
        Assert.Equal(first.Refund, repeated.Refund);
        Assert.Equal(RefundStatus.Succeeded, rest.Refund!.Status);
        RefundAssert.RefusedAsExceeding(beyond, 0.01m);
        await RefundAssert.SingleFailedEventAsync(
            _db, beyond.Refund!.RefundId, RefundRejectionCodes.ExceedsRefundableAmount);

        // The provider refunded exactly the two accepted refunds, once each.
        var providerRefunds = await ProviderRefundsAsync(payment);
        Assert.Equal(2, providerRefunds.Count);
        Assert.All(providerRefunds, refund => Assert.Equal(ProviderRefundStatus.Succeeded, refund.Status));
        Assert.Equal(100m, providerRefunds.Sum(refund => refund.Amount));
        var firstProviderRefund = Assert.Single(providerRefunds, refund => refund.RefundId == firstId);

        var stored = await _db.ReadRefundAsync(firstId);
        Assert.Equal(firstProviderRefund.Id, stored!.ProviderRefundId);
        Assert.Equal(PaymentStatus.Succeeded, (await _db.ReadPaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task ProviderDecline_IsStoredAsFailed_AndDoesNotConsumeTheAmount()
    {
        var payment = await PayAsync(100m);
        var declinedId = Guid.NewGuid();

        var declined = await RefundAsync(payment.Id, declinedId, DeclinedAmount);
        var full = await RefundAsync(payment.Id, Guid.NewGuid(), 100m);

        Assert.Equal(RefundRequestStatus.Created, declined.Status);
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
        Assert.Empty(await ProviderRefundsAsync(payment));

        // With the right key, a repeated request completes the same refund.
        var retry = await RefundAsync(payment.Id, refundId, 40m);

        Assert.Equal(RefundRequestStatus.Existing, retry.Status);
        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Single(await ProviderRefundsAsync(payment));
    }

    [Fact]
    public async Task LostProviderResponse_IsRecovered_WithoutASecondRefund()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();
        _faults.LoseNextResponse();

        var lost = await RefundAsync(payment.Id, refundId, 60m);

        Assert.Equal(RefundRequestStatus.Created, lost.Status);
        Assert.Equal(RefundStatus.Pending, lost.Refund!.Status);
        Assert.Single(await ProviderRefundsAsync(payment));

        var retry = await RefundAsync(payment.Id, refundId, 60m);

        Assert.Equal(RefundRequestStatus.Existing, retry.Status);
        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        var providerRefund = Assert.Single(await ProviderRefundsAsync(payment));
        Assert.Equal(60m, providerRefund.Amount);
    }

    [Fact]
    public async Task PaymentMadeBeforeAProviderRestart_CanBeRefunded()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();
        await _provider.DisposeAsync();
        _provider = CreateProvider();

        var result = await _db.UseServiceAsync(
            CreateProviderClient(PaymentServiceFactory.ProviderApiKey),
            _clock,
            service => service.RequestRefundAsync(payment.Id, refundId, 40m, "EUR"));

        Assert.Equal(RefundRequestStatus.Created, result.Status);
        Assert.Equal(RefundStatus.Succeeded, result.Refund!.Status);
        var providerRefund = Assert.Single(await ProviderRefundsAsync(payment));
        Assert.Equal(refundId, providerRefund.RefundId);
        Assert.Equal(40m, providerRefund.Amount);
    }

    [Fact]
    public async Task PaymentUnknownToTheProvider_KeepsTheRefundPending()
    {
        // For example a payment made before the provider persisted its state.
        var payment = await _db.SeedPaymentAsync(amount: 50m);
        var refundId = Guid.NewGuid();

        var result = await RefundAsync(payment.Id, refundId, 20m);
        var retry = await RefundAsync(payment.Id, refundId, 20m);

        Assert.Equal(RefundRequestStatus.Created, result.Status);
        Assert.Equal(RefundStatus.Pending, result.Refund!.Status);
        Assert.Equal(RefundRequestStatus.Existing, retry.Status);
        Assert.Equal(RefundStatus.Pending, retry.Refund!.Status);
        Assert.Equal(20m, await _db.ReservedAsync(payment.Id));
    }

    [Fact]
    public async Task RefundCommand_ThroughTheRealProvider_RefundsOnce_AndAnnouncesTheSuccess()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();

        Assert.Equal(RefundCommandDisposition.Ack, await HandleCommandAsync(payment, refundId, 60m));
        Assert.Equal(RefundCommandDisposition.Ack, await HandleCommandAsync(payment, refundId, 60m));

        var providerRefund = Assert.Single(await ProviderRefundsAsync(payment));
        Assert.Equal(refundId, providerRefund.RefundId);
        Assert.Equal(60m, providerRefund.Amount);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task RefundCommand_DeclinedByTheRealProvider_AnnouncesTheFailure()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();

        Assert.Equal(RefundCommandDisposition.Ack, await HandleCommandAsync(payment, refundId, DeclinedAmount));

        Assert.Equal(RefundStatus.Failed, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(0m, await _db.ReservedAsync(payment.Id));
        await RefundAssert.SingleFailedEventAsync(_db, refundId, "Refund.Declined");
    }

    [Fact]
    public async Task RefundCommand_WithALostProviderResponse_IsRetried_AndRefundsOnce()
    {
        var payment = await PayAsync(100m);
        var refundId = Guid.NewGuid();
        _faults.LoseNextResponse();

        Assert.Equal(RefundCommandDisposition.Retry, await HandleCommandAsync(payment, refundId, 60m));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));

        Assert.Equal(RefundCommandDisposition.Ack, await HandleCommandAsync(payment, refundId, 60m));

        var providerRefund = Assert.Single(await ProviderRefundsAsync(payment));
        Assert.Equal(refundId, providerRefund.RefundId);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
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
