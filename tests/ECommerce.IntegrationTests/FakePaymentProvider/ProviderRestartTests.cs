using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.FakePaymentProvider;

/// <summary>
/// Sessions, refund decisions and webhook contents survive a restart: a
/// second provider host on the same database continues where the first
/// stopped.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class ProviderRestartTests(SqlServerFixture sqlServer)
{
    private const decimal DeclinedAmount = 1.23m;

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentQueue<(string Body, string Signature)> _webhooks = new();

    [Fact]
    public async Task RestartedProvider_KeepsSessionsAndRefunds_AndStaysIdempotent()
    {
        var connectionString = sqlServer.CreateConnectionString("ProviderRestart");
        var paid = NewSession();
        var open = NewSession();
        var refund = new { refundId = Guid.NewGuid(), amount = 30m, currency = "EUR" };
        var declined = new { refundId = Guid.NewGuid(), amount = DeclinedAmount, currency = "EUR" };
        string paidSession, openSession, refundBody, declinedBody, paidId, openId;

        await using (var provider = CreateProvider(connectionString, DeclinedAmount))
        {
            using var client = CreateClient(provider);
            paidSession = await PostAsync(client, "api/payments", paid, HttpStatusCode.Created);
            openSession = await PostAsync(client, "api/payments", open, HttpStatusCode.Created);
            paidId = SessionId(paidSession);
            openId = SessionId(openSession);

            Assert.Equal(SessionCompletionResult.Completed, await SucceedAsync(provider, paidId));

            refundBody = await PostAsync(client, RefundsOf(paidId), refund, HttpStatusCode.Created);
            declinedBody = await PostAsync(client, RefundsOf(paidId), declined, HttpStatusCode.Created);
            Assert.Contains("Refund.Declined", declinedBody);
        }

        _clock.Advance(TimeSpan.FromMinutes(1));

        // The decline simulation is off now: a stored decision must not
        // be made again.
        await using (var provider = CreateProvider(connectionString, declinedAmount: null))
        {
            using var client = CreateClient(provider);

            Assert.Equal(paidSession, await PostAsync(client, "api/payments", paid, HttpStatusCode.OK));
            Assert.Equal(openSession, await PostAsync(client, "api/payments", open, HttpStatusCode.OK));
            Assert.Equal(refundBody, await PostAsync(client, RefundsOf(paidId), refund, HttpStatusCode.OK));
            Assert.Equal(declinedBody, await PostAsync(client, RefundsOf(paidId), declined, HttpStatusCode.OK));

            // The earlier refund still counts against the paid amount.
            var rest = await PostAsync(client, RefundsOf(paidId), NewRefund(70m), HttpStatusCode.Created);
            var beyond = await PostAsync(client, RefundsOf(paidId), NewRefund(0.01m), HttpStatusCode.Created);
            Assert.Contains("\"Succeeded\"", rest);
            Assert.Contains("Refund.ExceedsRefundableAmount", beyond);

            // The resent webhook is identical, including paidAt and signature.
            Assert.Equal(SessionCompletionResult.AlreadyCompleted, await SucceedAsync(provider, paidId));
            Assert.Equal(2, _webhooks.Count);
            Assert.Single(_webhooks.Distinct());

            // A session left open can still be paid.
            Assert.Equal(SessionCompletionResult.Completed, await SucceedAsync(provider, openId));
        }
    }

    private FakePaymentProviderFactory CreateProvider(string connectionString, decimal? declinedAmount) =>
        new(connectionString, _clock, () => new RecordingHandler(_webhooks), declinedAmount);

    private object NewSession() => new
    {
        paymentId = Guid.NewGuid(),
        amount = 100m,
        currency = "EUR",
        expiresAtUtc = _clock.GetUtcNow().AddMinutes(30)
    };

    private static object NewRefund(decimal amount) =>
        new { refundId = Guid.NewGuid(), amount, currency = "EUR" };

    private static string RefundsOf(string sessionId) => $"api/payments/{sessionId}/refunds";

    private static string SessionId(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("providerPaymentId").GetString()!;
    }

    private static HttpClient CreateClient(FakePaymentProviderFactory provider)
    {
        var client = provider.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Api-Key", PaymentServiceFactory.ProviderApiKey);
        return client;
    }

    private static Task<SessionCompletionResult> SucceedAsync(FakePaymentProviderFactory provider, string sessionId) =>
        provider.UseSessionsAsync(sessions =>
            sessions.CompleteSessionAsync(sessionId, true, CancellationToken.None));

    private static async Task<string> PostAsync(
        HttpClient client,
        string path,
        object body,
        HttpStatusCode expectedStatus)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expectedStatus, $"{(int)response.StatusCode}: {content}");
        return content;
    }

    private sealed class RecordingHandler(
        ConcurrentQueue<(string Body, string Signature)> webhooks) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            webhooks.Enqueue((
                await request.Content!.ReadAsStringAsync(cancellationToken),
                request.Headers.GetValues("X-FakeProvider-Signature").Single()));

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
