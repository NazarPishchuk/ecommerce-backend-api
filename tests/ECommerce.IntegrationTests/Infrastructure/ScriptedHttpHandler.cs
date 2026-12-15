using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// HTTP handler that answers requests with a scripted sequence of
/// responses and records the payment id of every request body.
/// </summary>
public sealed class ScriptedHttpHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<CancellationToken, Task<HttpResponseMessage>>> _script = new();

    public ConcurrentQueue<Guid> PaymentIds { get; } = new();

    public ScriptedHttpHandler Then(HttpStatusCode statusCode, string body = "")
    {
        _script.Enqueue(_ => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        }));

        return this;
    }

    public ScriptedHttpHandler ThenHang()
    {
        _script.Enqueue(async cancellationToken =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        });

        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Content is not null)
        {
            using var body = JsonDocument.Parse(
                await request.Content.ReadAsStringAsync(cancellationToken));

            PaymentIds.Enqueue(body.RootElement.GetProperty("paymentId").GetGuid());
        }

        if (!_script.TryDequeue(out var next))
        {
            throw new InvalidOperationException("No scripted response left.");
        }

        return await next(cancellationToken);
    }
}
