using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.IntegrationTests.FakePaymentProvider;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// The fake provider's refund API is server-to-server: it requires the
/// merchant key and is idempotent by refund id. The customer-facing
/// checkout page and session creation stay as they were.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class ProviderRefundApiTests(FakeProviderDatabaseFixture fixture)
    : IClassFixture<FakeProviderDatabaseFixture>, IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private FakePaymentProviderFactory _provider = null!;

    public Task InitializeAsync()
    {
        _provider = new FakePaymentProviderFactory(
            fixture.Database.ConnectionString,
            _clock,
            () => new NoWebhookHandler());

        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    private Task<PaymentSession> CreateSessionAsync(FakePaymentStatus status = FakePaymentStatus.Succeeded) =>
        fixture.Database.SeedSessionAsync(_clock.GetUtcNow(), status: status);

    private HttpClient CreateClient(params string[] apiKeys)
    {
        var client = _provider.CreateClient();

        foreach (var apiKey in apiKeys)
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Internal-Api-Key", apiKey);

        return client;
    }

    private static Task<HttpResponseMessage> PostRefundAsync(
        HttpClient client,
        string sessionId,
        object body) =>
        client.PostAsJsonAsync($"api/payments/{sessionId}/refunds", body);

    public static TheoryData<string[]> InvalidKeys() => new()
    {
        Array.Empty<string>(),
        new[] { "wrong-key" },
        new[] { PaymentServiceFactory.ProviderApiKey, PaymentServiceFactory.ProviderApiKey },
        new[] { PaymentServiceFactory.InternalApiKey }
    };

    [Theory]
    [MemberData(nameof(InvalidKeys))]
    public async Task RefundWithoutTheMerchantKey_Is401_AndNothingIsRefunded(string[] apiKeys)
    {
        var session = await CreateSessionAsync();
        using var client = CreateClient(apiKeys);

        using var valid = await PostRefundAsync(client, session.Id, new { refundId = Guid.NewGuid(), amount = 10m, currency = "EUR" });
        using var invalid = await PostRefundAsync(client, session.Id, new { amount = -1m });

        Assert.Equal(HttpStatusCode.Unauthorized, valid.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.Empty(await fixture.Database.ReadRefundsAsync(session.Id));
    }

    [Fact]
    public async Task RefundWithTheMerchantKey_Is201_ThenTheSameRefundWith200()
    {
        var session = await CreateSessionAsync();
        var refundId = Guid.NewGuid();
        using var client = CreateClient(PaymentServiceFactory.ProviderApiKey);
        var body = new { refundId, amount = 30m, currency = "eur" };

        using var created = await PostRefundAsync(client, session.Id, body);
        using var repeated = await PostRefundAsync(client, session.Id, body);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);

        var createdJson = await created.Content.ReadAsStringAsync();
        Assert.Equal(createdJson, await repeated.Content.ReadAsStringAsync());

        using var json = JsonDocument.Parse(createdJson);
        var root = json.RootElement;
        Assert.Equal(refundId, root.GetProperty("refundId").GetGuid());
        Assert.Equal(session.Id, root.GetProperty("providerPaymentId").GetString());
        Assert.StartsWith("fake_re_", root.GetProperty("providerRefundId").GetString());
        Assert.Equal(30m, root.GetProperty("amount").GetDecimal());
        Assert.Equal("EUR", root.GetProperty("currency").GetString());
        Assert.Equal("Succeeded", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("failureCode").ValueKind);

        Assert.Single(await fixture.Database.ReadRefundsAsync(session.Id));
    }

    [Fact]
    public async Task BusinessRefusal_IsAFailedRefund_NotAnError()
    {
        var session = await CreateSessionAsync(FakePaymentStatus.Failed);
        using var client = CreateClient(PaymentServiceFactory.ProviderApiKey);

        using var response = await PostRefundAsync(client, session.Id, new { refundId = Guid.NewGuid(), amount = 10m, currency = "EUR" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Failed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("Refund.PaymentNotSucceeded", json.RootElement.GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task UnknownPayment_MismatchAndInvalidBody_AreNotStored()
    {
        var session = await CreateSessionAsync();
        var refundId = Guid.NewGuid();
        using var client = CreateClient(PaymentServiceFactory.ProviderApiKey);
        (await PostRefundAsync(client, session.Id, new { refundId, amount = 10m, currency = "EUR" })).Dispose();

        using var unknown = await PostRefundAsync(client, "fake_missing", new { refundId = Guid.NewGuid(), amount = 10m, currency = "EUR" });
        using var mismatch = await PostRefundAsync(client, session.Id, new { refundId, amount = 11m, currency = "EUR" });
        using var invalid = await PostRefundAsync(client, session.Id, new { refundId = Guid.NewGuid(), amount = 10.001m, currency = "EUR" });

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("Payment.NotFound", await unknown.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        Assert.Contains("Refund.ParametersMismatch", await mismatch.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Single(await fixture.Database.ReadRefundsAsync(session.Id));
    }

    [Fact]
    public async Task CheckoutPageAndSessionCreation_StayPublic()
    {
        using var client = CreateClient();

        using var created = await client.PostAsJsonAsync("api/payments", new
        {
            paymentId = Guid.NewGuid(),
            amount = 10m,
            currency = "EUR",
            expiresAtUtc = _clock.GetUtcNow().AddMinutes(30)
        });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var sessionId = json.RootElement.GetProperty("providerPaymentId").GetString();

        using var page = await client.GetAsync($"pay/{sessionId}");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains(sessionId!, await page.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SessionAmountWithMoreThanTwoDecimals_Is400_AndIsNotStored()
    {
        var paymentId = Guid.NewGuid();
        using var client = CreateClient();

        using var response = await client.PostAsJsonAsync("api/payments", new
        {
            paymentId,
            amount = 10.001m,
            currency = "EUR",
            expiresAtUtc = _clock.GetUtcNow().AddMinutes(30)
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await fixture.Database.CountSessionsAsync(paymentId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short-key")]
    public void Provider_DoesNotStartWithoutAValidMerchantKey(string merchantApiKey)
    {
        using var misconfigured = _provider.WithWebHostBuilder(builder =>
            builder.UseSetting("FakePaymentProvider:MerchantApiKey", merchantApiKey));

        var exception = Assert.Throws<OptionsValidationException>(() => misconfigured.CreateClient());
        Assert.Contains("MerchantApiKey", exception.Message);
    }

    private sealed class NoWebhookHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No webhook is expected.");
    }
}
