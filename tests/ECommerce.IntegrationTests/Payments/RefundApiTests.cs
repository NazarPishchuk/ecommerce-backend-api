using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ECommerce.Contracts.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using Microsoft.AspNetCore.Hosting;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// PaymentService's internal refund API over HTTP: 201 for a new refund,
/// 200 for an existing one (also while pending), business refusals as
/// 404/409 with a code, and nothing processed without the internal key.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundApiTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly FakeProvider _provider = new();
    private RefundTestDatabase _db = null!;
    private PaymentServiceFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var connectionString = sqlServer.CreateConnectionString(nameof(RefundApiTests));
        _db = new RefundTestDatabase(connectionString);
        _factory = new PaymentServiceFactory(connectionString, _provider);
        await _factory.MigrateAsync();
        _client = _factory.CreateInternalClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    private Task<HttpResponseMessage> PostAsync(
        Guid paymentId,
        object body,
        HttpClient? client = null) =>
        (client ?? _client).PostAsJsonAsync($"api/payments/{paymentId}/refunds", body);

    private Task<HttpResponseMessage> PostAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount,
        string currency = "EUR") =>
        PostAsync(paymentId, new { refundId, amount, currency });

    private static async Task<RefundDto> ReadRefundAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<RefundDto>(JsonOptions))!;

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<PaymentApiError>(JsonOptions))?.Code;

    [Fact]
    public async Task NewRefund_Is201WithLocation_AndRepeatingIt_Is200WithTheSameRefund()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();

        using var created = await PostAsync(payment.Id, refundId, 40m);
        using var repeated = await PostAsync(payment.Id, refundId, 40m);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(
            $"/api/payments/{payment.Id}/refunds/{refundId}",
            created.Headers.Location!.AbsolutePath,
            ignoreCase: true);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);

        var first = await ReadRefundAsync(created);
        Assert.Equal(refundId, first.RefundId);
        Assert.Equal(payment.Id, first.PaymentId);
        Assert.Equal(40m, first.Amount);
        Assert.Equal("EUR", first.Currency);
        Assert.Equal(RefundStatus.Succeeded, first.Status);
        Assert.NotNull(first.CompletedAtUtc);
        Assert.Null(first.FailureCode);
        Assert.Equal(first, await ReadRefundAsync(repeated));
        Assert.Equal(1, _provider.FinancialEffects);

        // Statuses are strings on the wire.
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.Equal("Succeeded", json.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task PendingRefund_Is201ThenIsResumedWith200()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new TaskCanceledException("Timed out.", new TimeoutException()));

        using var created = await PostAsync(payment.Id, refundId, 40m);
        using var resumed = await PostAsync(payment.Id, refundId, 40m);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(RefundStatus.Pending, (await ReadRefundAsync(created)).Status);
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal(RefundStatus.Succeeded, (await ReadRefundAsync(resumed)).Status);
    }

    [Fact]
    public async Task DeclinedRefund_IsReportedAsFailedResource()
    {
        var payment = await _db.SeedPaymentAsync();
        _provider.RefundDecision = (_, _) =>
            new ECommerce.PaymentService.Providers.PaymentProviderRefundResult.Failed("Refund.Declined", null);

        using var response = await PostAsync(payment.Id, Guid.NewGuid(), 10m);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var refund = await ReadRefundAsync(response);
        Assert.Equal(RefundStatus.Failed, refund.Status);
        Assert.Equal("Refund.Declined", refund.FailureCode);
    }

    [Fact]
    public async Task UnknownPayment_Is404WithCode()
    {
        using var response = await PostAsync(Guid.NewGuid(), Guid.NewGuid(), 10m);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(RefundApiErrorCodes.PaymentNotFound, await ReadCodeAsync(response));
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Failed)]
    public async Task PaymentThatHasNotSucceeded_Is409(PaymentStatus status)
    {
        var payment = await _db.SeedPaymentAsync(status: status);

        using var response = await PostAsync(payment.Id, Guid.NewGuid(), 10m);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(RefundApiErrorCodes.PaymentNotRefundable, await ReadCodeAsync(response));
    }

    [Fact]
    public async Task BusinessConflicts_Are409WithTheirCodes()
    {
        var payment = await _db.SeedPaymentAsync(amount: 50m);
        var refundId = Guid.NewGuid();
        (await PostAsync(payment.Id, refundId, 30m)).Dispose();

        using var currency = await PostAsync(payment.Id, Guid.NewGuid(), 10m, "USD");
        using var exceeds = await PostAsync(payment.Id, Guid.NewGuid(), 20.01m);
        using var mismatch = await PostAsync(payment.Id, refundId, 31m);

        Assert.Equal(HttpStatusCode.Conflict, currency.StatusCode);
        Assert.Equal(RefundApiErrorCodes.CurrencyMismatch, await ReadCodeAsync(currency));
        Assert.Equal(HttpStatusCode.Conflict, exceeds.StatusCode);
        Assert.Equal(RefundApiErrorCodes.ExceedsRefundableAmount, await ReadCodeAsync(exceeds));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        Assert.Equal(RefundApiErrorCodes.ParametersMismatch, await ReadCodeAsync(mismatch));
        Assert.Single(await _db.ReadRefundsAsync(payment.Id));
    }

    public static TheoryData<string> InvalidBodies() => new()
    {
        """{"refundId":"00000000-0000-0000-0000-000000000000","amount":10,"currency":"EUR"}""",
        """{"amount":10,"currency":"EUR"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":0,"currency":"EUR"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":-5,"currency":"EUR"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":10.123,"currency":"EUR"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":1000000000,"currency":"EUR"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":10,"currency":"EU"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":10,"currency":"EURO"}""",
        """{"refundId":"8d7f5c1e-1111-4c3e-9a55-6a3e2b1c0d01","amount":10}"""
    };

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task InvalidRequest_Is400_AndNothingIsStored(string body)
    {
        var payment = await _db.SeedPaymentAsync();

        using var response = await _client.PostAsync(
            $"api/payments/{payment.Id}/refunds",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Fact]
    public async Task AmountWithTrailingZeros_IsAccepted()
    {
        var payment = await _db.SeedPaymentAsync();

        using var response = await _client.PostAsync(
            $"api/payments/{payment.Id}/refunds",
            new StringContent(
                $$"""{"refundId":"{{Guid.NewGuid()}}","amount":10.500,"currency":"eur"}""",
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(10.5m, (await ReadRefundAsync(response)).Amount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task MissingOrWrongKey_Is401_BeforeAnythingIsProcessed(string? apiKey)
    {
        var payment = await _db.SeedPaymentAsync();
        using var client = _factory.CreateDefaultClient(new Uri("http://localhost/"));

        if (apiKey is not null)
            client.DefaultRequestHeaders.Add("X-Internal-Api-Key", apiKey);

        using var valid = await PostAsync(payment.Id, new { refundId = Guid.NewGuid(), amount = 10m, currency = "EUR" }, client);
        using var invalid = await PostAsync(payment.Id, new { amount = -1m }, client);
        using var read = await client.GetAsync($"api/payments/{payment.Id}/refunds/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, valid.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Fact]
    public async Task Get_ReturnsTheRefundOfThatPaymentOnly_WithoutCallingTheProvider()
    {
        var payment = await _db.SeedPaymentAsync();
        var other = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new HttpRequestException("Unavailable."));
        using var created = await PostAsync(payment.Id, refundId, 10m);
        var calls = _provider.RefundCalls;

        using var own = await _client.GetAsync($"api/payments/{payment.Id}/refunds/{refundId}");
        using var foreign = await _client.GetAsync($"api/payments/{other.Id}/refunds/{refundId}");
        using var unknown = await _client.GetAsync($"api/payments/{payment.Id}/refunds/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var ownRefund = await ReadRefundAsync(own);
        Assert.Equal(await ReadRefundAsync(created), ownRefund);
        Assert.Equal(RefundStatus.Pending, ownRefund.Status);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(calls, _provider.RefundCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short-key")]
    public void PaymentService_DoesNotStartWithoutAValidProviderKey(string apiKey)
    {
        using var misconfigured = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("FakePaymentProvider:ApiKey", apiKey));

        var exception = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => misconfigured.CreateClient());
        Assert.Contains("FakePaymentProvider:ApiKey", exception.Message);
    }
}
