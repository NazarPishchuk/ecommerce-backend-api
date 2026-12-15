using System.Collections.Concurrent;
using ECommerce.PaymentService.Providers;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Payment provider that, like FakePaymentProvider, returns the same session
/// for the same payment id. Can be told to fail the next calls.
/// </summary>
public sealed class FakeProvider : IPaymentProvider
{
    private readonly ConcurrentDictionary<Guid, PaymentProviderResult> _sessions = new();
    private int _failuresLeft;
    private int _calls;

    public int Calls => _calls;

    public int SessionCount => _sessions.Count;

    public void FailNextCalls(int count) => _failuresLeft = count;

    public Task<PaymentProviderResult> CreatePaymentAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);

        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new HttpRequestException("Provider is unavailable.");
        }

        var session = _sessions.GetOrAdd(
            paymentId,
            id => new PaymentProviderResult(
                $"fake_{Guid.NewGuid():N}",
                $"https://provider.test/pay/{id:N}"));

        return Task.FromResult(session);
    }
}
