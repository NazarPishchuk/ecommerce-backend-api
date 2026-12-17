using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// PaymentService's internal refund API over HTTP. It is read-only: refunds
/// are requested only through RabbitMQ, so there is no route that creates
/// one, and reading requires the internal key.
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

    /// <summary>Requests a refund through PaymentService's own refund service.</summary>
    private async Task<RefundRequestResult> RequestRefundAsync(Guid paymentId, Guid refundId, decimal amount)
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<IRefundService>()
            .RequestRefundAsync(paymentId, refundId, amount, "EUR");
    }

    private static async Task<RefundDto> ReadRefundAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<RefundDto>(JsonOptions))!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreatingARefundOverHttp_HasNoRoute_AndNothingIsStored(bool withInternalKey)
    {
        var payment = await _db.SeedPaymentAsync();
        using var client = withInternalKey
            ? _factory.CreateInternalClient()
            : _factory.CreateDefaultClient(new Uri("http://localhost/"));

        using var response = await client.PostAsJsonAsync(
            $"api/payments/{payment.Id}/refunds",
            new { refundId = Guid.NewGuid(), amount = 10m, currency = "EUR" });

        // No template matches api/payments/{id}/refunds any more, so routing
        // answers 404 before the internal-key filter could run.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task ReadingWithAMissingOrWrongKey_Is401(string? apiKey)
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        await RequestRefundAsync(payment.Id, refundId, 10m);
        using var client = _factory.CreateDefaultClient(new Uri("http://localhost/"));

        if (apiKey is not null)
            client.DefaultRequestHeaders.Add("X-Internal-Api-Key", apiKey);

        using var read = await client.GetAsync($"api/payments/{payment.Id}/refunds/{refundId}");

        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
    }

    [Fact]
    public async Task Get_ReturnsTheRefundOfThatPaymentOnly_WithoutCallingTheProvider()
    {
        var payment = await _db.SeedPaymentAsync();
        var other = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new HttpRequestException("Unavailable."));
        var created = await RequestRefundAsync(payment.Id, refundId, 10m);
        var calls = _provider.RefundCalls;

        using var own = await _client.GetAsync($"api/payments/{payment.Id}/refunds/{refundId}");
        using var foreign = await _client.GetAsync($"api/payments/{other.Id}/refunds/{refundId}");
        using var unknown = await _client.GetAsync($"api/payments/{payment.Id}/refunds/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var ownRefund = await ReadRefundAsync(own);
        Assert.Equal(created.Refund, ownRefund);
        Assert.Equal(RefundStatus.Pending, ownRefund.Status);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(calls, _provider.RefundCalls);
    }

    [Fact]
    public async Task Get_ReturnsTerminalRefundsWithStringStatuses()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        await RequestRefundAsync(payment.Id, refundId, 40m);

        using var response = await _client.GetAsync($"api/payments/{payment.Id}/refunds/{refundId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var refund = await ReadRefundAsync(response);
        Assert.Equal(refundId, refund.RefundId);
        Assert.Equal(payment.Id, refund.PaymentId);
        Assert.Equal(40m, refund.Amount);
        Assert.Equal("EUR", refund.Currency);
        Assert.Equal(RefundStatus.Succeeded, refund.Status);
        Assert.NotNull(refund.CompletedAtUtc);
        Assert.Null(refund.FailureCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Succeeded", json.RootElement.GetProperty("status").GetString());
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
