using System.Net;
using System.Text;
using System.Text.Json;
using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ProviderClient = ECommerce.PaymentService.Providers.FakePaymentProvider;

namespace ECommerce.UnitTests.Payments;

/// <summary>
/// PaymentService's client of the provider's refund API trusts only a
/// complete final answer about exactly the requested refund of exactly the
/// requested payment. Everything else is thrown, so the refund stays pending.
/// </summary>
public sealed class ProviderRefundClientTests
{
    private const string ApiKey = "unit-tests-provider-api-key-0123456789";
    private const string ProviderPaymentId = "fake_0123456789abcdef";
    private const decimal Amount = 30.50m;
    private const string Currency = "EUR";

    private static readonly Guid RefundId = Guid.NewGuid();

    private static Task<PaymentProviderRefundResult> SendAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        TimeSpan? timeout = null,
        string providerPaymentId = ProviderPaymentId)
    {
        var httpClient = new HttpClient(new StubHandler(respond))
        {
            BaseAddress = new Uri("http://provider.test/"),
            Timeout = timeout ?? TimeSpan.FromSeconds(5)
        };

        var client = new ProviderClient(
            httpClient,
            Options.Create(new FakePaymentProviderOptions { ApiKey = ApiKey }),
            NullLogger<ProviderClient>.Instance);

        return client.RefundAsync(providerPaymentId, RefundId, Amount, Currency);
    }

    private static Task<PaymentProviderRefundResult> RespondAsync(
        HttpStatusCode statusCode,
        string? json = null)
    {
        return SendAsync((_, _) => Task.FromResult(
            new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json ?? string.Empty, Encoding.UTF8, "application/json")
            }));
    }

    private static string RefundJson(
        string status = "Succeeded",
        string? providerRefundId = "fake_re_1",
        string? failureCode = null,
        Guid? refundId = null,
        string providerPaymentId = ProviderPaymentId,
        decimal amount = Amount,
        string currency = Currency)
    {
        return JsonSerializer.Serialize(new
        {
            refundId = refundId ?? RefundId,
            providerPaymentId,
            providerRefundId,
            amount,
            currency,
            status,
            failureCode
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.OK)]
    public async Task SucceededRefund_IsAuthoritative(HttpStatusCode statusCode)
    {
        var result = await RespondAsync(statusCode, RefundJson());

        var succeeded = Assert.IsType<PaymentProviderRefundResult.Succeeded>(result);
        Assert.Equal("fake_re_1", succeeded.ProviderRefundId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.OK)]
    public async Task FailedRefund_IsAuthoritative(HttpStatusCode statusCode)
    {
        var result = await RespondAsync(
            statusCode,
            RefundJson("Failed", "fake_re_2", "Refund.Declined"));

        var failed = Assert.IsType<PaymentProviderRefundResult.Failed>(result);
        Assert.Equal("Refund.Declined", failed.FailureCode);
        Assert.Equal("fake_re_2", failed.ProviderRefundId);
    }

    [Fact]
    public async Task Request_CarriesTheMerchantKeyAndTheRefund()
    {
        HttpRequestMessage? sent = null;
        string? body = null;

        await SendAsync(
            async (request, cancellationToken) =>
            {
                sent = request;
                body = await request.Content!.ReadAsStringAsync(cancellationToken);

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(RefundJson(), Encoding.UTF8, "application/json")
                };
            });

        Assert.Equal(HttpMethod.Post, sent!.Method);
        Assert.Equal(
            $"http://provider.test/api/payments/{ProviderPaymentId}/refunds",
            sent.RequestUri!.ToString());
        Assert.Equal(ApiKey, Assert.Single(sent.Headers.GetValues("X-Internal-Api-Key")));

        using var json = JsonDocument.Parse(body!);
        Assert.Equal(RefundId, json.RootElement.GetProperty("refundId").GetGuid());
        Assert.Equal(Amount, json.RootElement.GetProperty("amount").GetDecimal());
        Assert.Equal(Currency, json.RootElement.GetProperty("currency").GetString());
    }

    public static TheoryData<string> UntrustworthyBodies() => new()
    {
        RefundJson(providerPaymentId: "fake_other"),
        RefundJson(refundId: Guid.NewGuid()),
        RefundJson(amount: Amount + 0.01m),
        RefundJson(currency: "USD"),
        RefundJson(status: "Pending"),
        RefundJson(status: "Refunded"),
        RefundJson(providerRefundId: null),
        RefundJson(providerRefundId: " "),
        RefundJson(failureCode: "Refund.Declined"),
        RefundJson(status: "Failed", failureCode: null),
        RefundJson(providerRefundId: new string('x', 201)),
        RefundJson(status: "Failed", failureCode: new string('x', 101)),
        """{"refundId":null,"providerPaymentId":null,"status":"Succeeded"}""",
        "{}",
        "null",
        "not json",
        ""
    };

    [Theory]
    [MemberData(nameof(UntrustworthyBodies))]
    public async Task AnswerThatDoesNotMatchTheRequest_IsNotTrusted(string body)
    {
        await Assert.ThrowsAsync<PaymentProviderProtocolException>(
            () => RespondAsync(HttpStatusCode.Created, body));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task RejectedKeyOrUnexpectedSuccessStatus_IsAProtocolFailure(HttpStatusCode statusCode)
    {
        await Assert.ThrowsAsync<PaymentProviderProtocolException>(
            () => RespondAsync(statusCode, RefundJson()));
    }

    [Fact]
    public async Task RefundIdHeldWithOtherParameters_IsAProtocolFailure()
    {
        await Assert.ThrowsAsync<PaymentProviderProtocolException>(
            () => RespondAsync(
                HttpStatusCode.Conflict,
                """{"code":"Refund.ParametersMismatch","error":"..."}"""));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"code":"Payment.NotFound","error":"..."}""")]
    [InlineData(HttpStatusCode.Conflict, """{"code":"Something.Else","error":"..."}""")]
    [InlineData(HttpStatusCode.BadRequest, "")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    public async Task OtherFailureStatus_IsATransportFailure(HttpStatusCode statusCode, string body)
    {
        await Assert.ThrowsAsync<HttpRequestException>(
            () => RespondAsync(statusCode, body));
    }

    [Fact]
    public async Task ProviderTimeout_IsACancellationThatTheCallerDidNotRequest()
    {
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SendAsync(
                async (_, cancellationToken) =>
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    throw new InvalidOperationException("Unreachable.");
                },
                timeout: TimeSpan.FromMilliseconds(200)));

        Assert.IsType<TimeoutException>(exception.InnerException);
    }

    [Fact]
    public async Task ProviderPaymentId_IsEscapedInThePath()
    {
        Uri? uri = null;

        await Assert.ThrowsAsync<PaymentProviderProtocolException>(() => SendAsync(
            (request, _) =>
            {
                uri = request.RequestUri;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(RefundJson(), Encoding.UTF8, "application/json")
                });
            },
            providerPaymentId: "a/b?c"));

        Assert.Equal("/api/payments/a%2Fb%3Fc/refunds", uri!.AbsolutePath);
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
