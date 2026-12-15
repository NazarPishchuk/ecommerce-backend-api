using System.Net;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// HTTP status codes alone never change the financial state: after a timeout
/// the attempt may exist, so later 400/401/5xx answers keep the order in
/// PaymentPending and every retry repeats the same payment id.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentTransportFailureTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly ScriptedHttpHandler _handler = new();
    private ApiTestHost _host = null!;

    public async Task InitializeAsync()
    {
        var httpClient = new HttpClient(_handler)
        {
            BaseAddress = new Uri("http://payment-service.test/"),
            Timeout = TimeSpan.FromMilliseconds(300)
        };

        _host = await ApiTestHost.CreateAsync(
            sqlServer.CreateConnectionString(nameof(PaymentTransportFailureTests)),
            services => services.AddScoped<IPaymentGateway>(_ =>
                new PaymentServiceClient(
                    httpClient,
                    NullLogger<PaymentServiceClient>.Instance)));
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task TimeoutThenClientErrors_KeepPaymentPendingWithTheSameAttempt()
    {
        var (shop, orderId) = await _host.CreateOrderAsync();
        _handler
            .ThenHang()
            .Then(HttpStatusCode.BadRequest, """{"title":"One or more validation errors occurred."}""")
            .Then(HttpStatusCode.Unauthorized)
            .Then(HttpStatusCode.InternalServerError)
            .Then(HttpStatusCode.Conflict, """{"error":"unknown conflict"}""");

        var results = new List<Result<CreateOrderPaymentResult>>();
        for (var call = 0; call < 5; call++)
        {
            results.Add(await _host.PayAsync(orderId, shop.CustomerId));
        }

        Assert.All(results, r => Assert.Equal(ErrorType.Unavailable, r.Error!.Type));

        var order = await _host.GetOrderAsync(orderId);
        Assert.Equal(OrderPaymentStatus.PaymentPending, order.PaymentStatus);
        Assert.NotNull(order.PaymentAttemptId);
        Assert.Equal(5, _handler.PaymentIds.Count);
        Assert.All(_handler.PaymentIds, id => Assert.Equal(order.PaymentAttemptId, id));
    }

    [Fact]
    public async Task TimeoutThenPaymentFound_ReturnsTheSamePaymentUrl()
    {
        var (shop, orderId) = await _host.CreateOrderAsync();
        _handler.ThenHang();

        var timedOut = await _host.PayAsync(orderId, shop.CustomerId);
        var attemptId = (await _host.GetOrderAsync(orderId)).PaymentAttemptId!.Value;

        _handler.Then(
            HttpStatusCode.OK,
            $$"""{"paymentId":"{{attemptId}}","status":"Pending","paymentUrl":"https://provider.test/pay/1"}""");

        var retry = await _host.PayAsync(orderId, shop.CustomerId);

        Assert.Equal(ErrorType.Unavailable, timedOut.Error!.Type);
        Assert.True(retry.IsSuccess);
        Assert.Equal(attemptId, retry.Value!.PaymentId);
        Assert.Equal("https://provider.test/pay/1", retry.Value.PaymentUrl);
    }
}
