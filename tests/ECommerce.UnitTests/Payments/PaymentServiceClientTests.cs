using System.Net;
using System.Text;
using ECommerce.Application.Payments;
using ECommerce.Contracts.Payments;
using ECommerce.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.UnitTests.Payments;

public sealed class PaymentServiceClientTests
{
    private static readonly DateTimeOffset Deadline =
        new(2026, 12, 15, 10, 30, 0, 123, TimeSpan.Zero);

    private static readonly PaymentGatewayRequest Request =
        new(Guid.NewGuid(), 42, 99.90m, "EUR", Deadline.AddTicks(4567));

    private static Task<PaymentGatewayResult> SendAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        TimeSpan? timeout = null)
    {
        var httpClient = new HttpClient(new StubHandler(respond))
        {
            BaseAddress = new Uri("http://payment-service.test/"),
            Timeout = timeout ?? TimeSpan.FromSeconds(5)
        };

        var client = new PaymentServiceClient(
            httpClient,
            NullLogger<PaymentServiceClient>.Instance);

        return client.CreatePaymentAsync(Request, CancellationToken.None);
    }

    private static Task<PaymentGatewayResult> RespondAsync(
        HttpStatusCode statusCode,
        string? json = null)
    {
        return SendAsync((_, _) => Task.FromResult(
            new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(
                    json ?? string.Empty,
                    Encoding.UTF8,
                    "application/json")
            }));
    }

    private static string PaymentJson(string status, string? url, Guid? paymentId = null) =>
        $$"""{"paymentId":"{{paymentId ?? Request.PaymentId}}","status":"{{status}}","paymentUrl":{{(url is null ? "null" : $"\"{url}\"")}}}""";

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.OK)]
    public async Task PendingPayment_IsPending(HttpStatusCode statusCode)
    {
        var result = await RespondAsync(statusCode, PaymentJson("Pending", "https://pay.test/1"));

        var pending = Assert.IsType<PaymentGatewayResult.Pending>(result);
        Assert.Equal(Request.PaymentId, pending.PaymentId);
        Assert.Equal("https://pay.test/1", pending.PaymentUrl);
    }

    [Fact]
    public async Task SucceededPayment_IsAttemptSucceeded()
    {
        var result = await RespondAsync(HttpStatusCode.OK, PaymentJson("Succeeded", null));

        Assert.IsType<PaymentGatewayResult.AttemptSucceeded>(result);
    }

    [Fact]
    public async Task FailedPayment_IsAttemptFailed()
    {
        var result = await RespondAsync(HttpStatusCode.OK, PaymentJson("Failed", null));

        var failed = Assert.IsType<PaymentGatewayResult.AttemptFailed>(result);
        Assert.Equal(Request.PaymentId, failed.PaymentId);
    }

    [Theory]
    [InlineData(PaymentApiErrorCodes.ParametersMismatch)]
    [InlineData(PaymentApiErrorCodes.OrderHasAnotherActivePayment)]
    public async Task ConflictWithKnownCode_IsRejected(string code)
    {
        var result = await RespondAsync(
            HttpStatusCode.Conflict,
            $$"""{"code":"{{code}}","error":"..."}""");

        Assert.Equal(code, Assert.IsType<PaymentGatewayResult.Rejected>(result).Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"title":"validation"}""")]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.BadGateway, "")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.Conflict, """{"error":"no code"}""")]
    [InlineData(HttpStatusCode.Conflict, """{"code":"Payment.Unknown"}""")]
    [InlineData(HttpStatusCode.Conflict, "not json")]
    public async Task UnrecognisedStatusOrError_IsTransportFailure(HttpStatusCode statusCode, string body)
    {
        var result = await RespondAsync(statusCode, body);

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"paymentId":"00000000-0000-0000-0000-000000000000","status":"Pending","paymentUrl":"https://pay.test/1"}""")]
    [InlineData("""{"status":"Pending","paymentUrl":"https://pay.test/1"}""")]
    public async Task SuccessWithUnusableBody_IsTransportFailure(string body)
    {
        var result = await RespondAsync(HttpStatusCode.OK, body);

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Fact]
    public async Task SuccessForAnotherPaymentId_IsTransportFailure()
    {
        var result = await RespondAsync(
            HttpStatusCode.OK,
            PaymentJson("Pending", "https://pay.test/1", Guid.NewGuid()));

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Theory]
    [InlineData("Pending", null)]
    [InlineData("Pending", "")]
    [InlineData("Refunded", null)]
    public async Task UnexpectedPaymentState_IsTransportFailure(string status, string? url)
    {
        var result = await RespondAsync(HttpStatusCode.OK, PaymentJson(status, url));

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Fact]
    public async Task Timeout_IsTransportFailure()
    {
        var result = await SendAsync(
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("Unreachable.");
            },
            TimeSpan.FromMilliseconds(100));

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Fact]
    public async Task NetworkError_IsTransportFailure()
    {
        var result = await SendAsync((_, _) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused."));

        Assert.IsType<PaymentGatewayResult.TransportFailure>(result);
    }

    [Fact]
    public async Task CallerCancellation_IsNotSwallowed()
    {
        using var cancellation = new CancellationTokenSource();
        var httpClient = new HttpClient(new StubHandler(async (_, cancellationToken) =>
        {
            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }))
        {
            BaseAddress = new Uri("http://payment-service.test/")
        };

        var client = new PaymentServiceClient(
            httpClient,
            NullLogger<PaymentServiceClient>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CreatePaymentAsync(Request, cancellation.Token));
    }

    [Fact]
    public async Task Request_CarriesThePaymentAttemptAndOrderData()
    {
        string? body = null;

        await SendAsync(async (request, _) =>
        {
            body = await request.Content!.ReadAsStringAsync();

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        Assert.Contains($"\"paymentId\":\"{Request.PaymentId}\"", body);
        Assert.Contains("\"orderId\":42", body);
        Assert.Contains("\"amount\":99.90", body);
        Assert.Contains("\"currency\":\"EUR\"", body);

        // The absolute deadline is sent exactly, to the tick.
        using var json = System.Text.Json.JsonDocument.Parse(body!);
        Assert.Equal(
            Request.ExpiresAtUtc,
            json.RootElement.GetProperty("expiresAtUtc").GetDateTimeOffset());
    }

    [Fact]
    public async Task ConflictExpired_IsExpired()
    {
        var result = await RespondAsync(
            HttpStatusCode.Conflict,
            $$"""{"code":"{{PaymentApiErrorCodes.Expired}}","error":"..."}""");

        Assert.IsType<PaymentGatewayResult.Expired>(result);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return respond(request, cancellationToken);
        }
    }
}
