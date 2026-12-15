using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;
using ECommerce.Contracts.Payments;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// The Api's real <see cref="PaymentServiceClient"/> talking HTTP to
/// PaymentService: business answers are recognised, everything else is a
/// transport failure; the whole Api → PaymentService chain is idempotent.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentServiceHttpTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly FakeProvider _provider = new();
    private PaymentServiceFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new PaymentServiceFactory(
            sqlServer.CreateConnectionString("PaymentServiceHttp"),
            _provider);

        await _factory.MigrateAsync();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private PaymentServiceClient CreateClient(
        string apiKey = PaymentServiceFactory.InternalApiKey)
    {
        return new PaymentServiceClient(
            _factory.CreateInternalClient(apiKey),
            NullLogger<PaymentServiceClient>.Instance);
    }

    private static PaymentGatewayRequest Request(
        Guid? paymentId = null,
        int orderId = 1,
        decimal amount = 30m,
        DateTimeOffset? expiresAtUtc = null) =>
        new(
            paymentId ?? Guid.NewGuid(),
            orderId,
            amount,
            "EUR",
            expiresAtUtc ?? DateTimeOffset.UtcNow.AddMinutes(30));

    private async Task SetStatusAsync(Guid paymentId, PaymentStatus status)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentDbContext>()
            .Payments
            .Where(payment => payment.Id == paymentId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
    }

    [Fact]
    public async Task NewAndRepeatedRequest_ReturnPendingWithTheSameUrl()
    {
        var client = CreateClient();
        var request = Request();

        var first = await client.CreatePaymentAsync(request, CancellationToken.None);
        var second = await client.CreatePaymentAsync(request, CancellationToken.None);

        var created = Assert.IsType<PaymentGatewayResult.Pending>(first);
        var existing = Assert.IsType<PaymentGatewayResult.Pending>(second);
        Assert.Equal(request.PaymentId, created.PaymentId);
        Assert.Equal(created.PaymentUrl, existing.PaymentUrl);
    }

    [Fact]
    public async Task SameIdWithOtherAmount_IsRejectedAsParametersMismatch()
    {
        var client = CreateClient();
        var request = Request();
        await client.CreatePaymentAsync(request, CancellationToken.None);

        var result = await client.CreatePaymentAsync(
            request with { Amount = request.Amount + 1 },
            CancellationToken.None);

        var rejected = Assert.IsType<PaymentGatewayResult.Rejected>(result);
        Assert.Equal(PaymentApiErrorCodes.ParametersMismatch, rejected.Code);
    }

    [Fact]
    public async Task OtherIdForOrderWithActivePayment_IsRejected()
    {
        var client = CreateClient();
        await client.CreatePaymentAsync(Request(orderId: 7), CancellationToken.None);

        var result = await client.CreatePaymentAsync(Request(orderId: 7), CancellationToken.None);

        var rejected = Assert.IsType<PaymentGatewayResult.Rejected>(result);
        Assert.Equal(PaymentApiErrorCodes.OrderHasAnotherActivePayment, rejected.Code);
    }

    [Theory]
    [InlineData(PaymentStatus.Failed, typeof(PaymentGatewayResult.AttemptFailed))]
    [InlineData(PaymentStatus.Succeeded, typeof(PaymentGatewayResult.AttemptSucceeded))]
    public async Task FinishedAttempt_IsReportedAsTerminalBusinessResult(
        PaymentStatus status,
        Type expected)
    {
        var client = CreateClient();
        var request = Request();
        await client.CreatePaymentAsync(request, CancellationToken.None);
        await SetStatusAsync(request.PaymentId, status);

        var result = await client.CreatePaymentAsync(request, CancellationToken.None);

        Assert.IsType(expected, result);
    }

    [Fact]
    public async Task PassedDeadline_IsReportedAsExpired()
    {
        var request = Request(expiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(-1));

        var result = await CreateClient().CreatePaymentAsync(request, CancellationToken.None);

        Assert.IsType<PaymentGatewayResult.Expired>(result);
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public async Task SameIdWithOtherDeadline_IsRejectedAsParametersMismatch()
    {
        var client = CreateClient();
        var request = Request();
        await client.CreatePaymentAsync(request, CancellationToken.None);

        var result = await client.CreatePaymentAsync(
            request with { ExpiresAtUtc = request.ExpiresAtUtc.AddMinutes(30) },
            CancellationToken.None);

        var rejected = Assert.IsType<PaymentGatewayResult.Rejected>(result);
        Assert.Equal(PaymentApiErrorCodes.ParametersMismatch, rejected.Code);
    }

    [Fact]
    public async Task WrongApiKey_IsATransportFailure()
    {
        var result = await CreateClient("wrong-key").CreatePaymentAsync(
            Request(),
            CancellationToken.None);

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Fact]
    public async Task InvalidRequest_IsATransportFailure()
    {
        var result = await CreateClient().CreatePaymentAsync(
            Request(amount: 0m),
            CancellationToken.None);

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Fact]
    public async Task ConcurrentPayCalls_ThroughTheApi_CreateOnePayment()
    {
        var httpClient = _factory.CreateInternalClient();
        await using var api = await ApiTestHost.CreateAsync(
            sqlServer.CreateConnectionString("PaymentChainApi"),
            services => services.AddScoped<IPaymentGateway>(_ =>
                new PaymentServiceClient(
                    httpClient,
                    NullLogger<PaymentServiceClient>.Instance)));

        var (shop, orderId) = await api.CreateOrderAsync();

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => api.PayAsync(orderId, shop.CustomerId))));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Code));
        Assert.Single(results.Select(r => r.Value!.PaymentUrl).Distinct());

        var order = await api.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);

        await using var scope = _factory.Services.CreateAsyncScope();
        var payments = await scope.ServiceProvider.GetRequiredService<PaymentDbContext>()
            .Payments.AsNoTracking()
            .Where(payment => payment.OrderId == orderId)
            .ToListAsync();

        var payment = Assert.Single(payments);
        Assert.Equal(order.PaymentAttemptId, payment.Id);
        Assert.Equal(shop.OrderTotal, payment.Amount);
    }
}
