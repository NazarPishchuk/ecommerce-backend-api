using System.Collections.Concurrent;
using ECommerce.PaymentService.Providers;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Payment provider that, like FakePaymentProvider, returns the same session
/// for the same payment id. Records the deadline it receives and can be told
/// to fail the next calls, to answer that the deadline has passed, or to run
/// an action before answering (to simulate a slow provider).
/// </summary>
public sealed class FakeProvider : IPaymentProvider
{
    private readonly ConcurrentDictionary<Guid, PaymentProviderResult.SessionCreated> _sessions = new();
    private int _failuresLeft;
    private int _calls;

    public int Calls => _calls;

    public int SessionCount => _sessions.Count;

    /// <summary>The deadline of every request, by payment id (last one wins).</summary>
    public ConcurrentDictionary<Guid, DateTimeOffset> Deadlines { get; } = new();

    /// <summary>When set, a request without an existing session gets "expired".</summary>
    public bool ReportExpired { get; set; }

    /// <summary>Runs before the answer, e.g. to move a fake clock forward.</summary>
    public Action? BeforeAnswer { get; set; }

    public void FailNextCalls(int count) => _failuresLeft = count;

    public Task<PaymentProviderResult> CreatePaymentAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        Deadlines[paymentId] = expiresAtUtc;

        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new HttpRequestException("Provider is unavailable.");
        }

        if (ReportExpired && !_sessions.ContainsKey(paymentId))
        {
            return Task.FromResult<PaymentProviderResult>(
                new PaymentProviderResult.SessionExpired());
        }

        var session = _sessions.GetOrAdd(
            paymentId,
            id => new PaymentProviderResult.SessionCreated(
                $"fake_{Guid.NewGuid():N}",
                $"https://provider.test/pay/{id:N}"));

        BeforeAnswer?.Invoke();

        return Task.FromResult<PaymentProviderResult>(session);
    }
}
