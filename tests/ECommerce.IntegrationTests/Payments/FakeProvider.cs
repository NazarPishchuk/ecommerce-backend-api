using System.Collections.Concurrent;
using ECommerce.PaymentService.Providers;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Payment provider that, like FakePaymentProvider, returns the same session
/// for the same payment id. Records the deadline it receives and can be told
/// to fail the next calls, to answer that the deadline has passed, or to run
/// an action before answering (to simulate a slow provider).
/// <para>
/// Refunds are idempotent by refund id, like the real provider: the first
/// call decides the refund, later calls return the stored decision. A
/// "financial effect" is counted once per refund that succeeded. Faults can
/// be scripted before the decision (nothing happened) or after it (the
/// refund happened but the answer is lost).
/// </para>
/// </summary>
public sealed class FakeProvider : IPaymentProvider
{
    private readonly object _refundGate = new();
    private readonly Dictionary<Guid, StoredRefund> _refunds = new();
    private readonly ConcurrentQueue<RefundFault> _refundFaults = new();
    private int _refundCalls;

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
        string returnUrl,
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

    /// <summary>Every RefundAsync call, including repeated and failed ones.</summary>
    public int RefundCalls => Volatile.Read(ref _refundCalls);

    /// <summary>The parameters of every RefundAsync call, in call order.</summary>
    public ConcurrentQueue<(string ProviderPaymentId, Guid RefundId, decimal Amount, string Currency)> RefundRequests { get; } = new();

    /// <summary>Number of refunds that moved money (succeeded once each).</summary>
    public int FinancialEffects
    {
        get
        {
            lock (_refundGate)
            {
                return _refunds.Values.Count(refund => refund.Result is PaymentProviderRefundResult.Succeeded);
            }
        }
    }

    /// <summary>Total amount refunded, over all succeeded refunds.</summary>
    public decimal RefundedAmount
    {
        get
        {
            lock (_refundGate)
            {
                return _refunds.Values
                    .Where(refund => refund.Result is PaymentProviderRefundResult.Succeeded)
                    .Sum(refund => refund.Amount);
            }
        }
    }

    /// <summary>Decides a new refund; returning null (the default) lets it succeed.</summary>
    public Func<Guid, decimal, PaymentProviderRefundResult?>? RefundDecision { get; set; }

    /// <summary>Runs at the start of every refund call (e.g. to wait for a test signal).</summary>
    public Func<CancellationToken, Task>? BeforeRefund { get; set; }

    /// <summary>The next refund call throws before anything is decided.</summary>
    public void FailNextRefund(Exception exception) =>
        _refundFaults.Enqueue(new RefundFault(exception, AfterDecision: false));

    /// <summary>The next refund call decides and stores the refund, then throws.</summary>
    public void LoseNextRefundResponse(Exception exception) =>
        _refundFaults.Enqueue(new RefundFault(exception, AfterDecision: true));

    public async Task<PaymentProviderRefundResult> RefundAsync(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _refundCalls);
        RefundRequests.Enqueue((providerPaymentId, refundId, amount, currency));

        if (BeforeRefund is { } beforeRefund)
            await beforeRefund(cancellationToken);

        _refundFaults.TryDequeue(out var fault);

        if (fault is { AfterDecision: false })
            throw fault.Exception;

        PaymentProviderRefundResult result;

        lock (_refundGate)
        {
            if (!_refunds.TryGetValue(refundId, out var stored))
            {
                var decided = RefundDecision?.Invoke(refundId, amount)
                    ?? new PaymentProviderRefundResult.Succeeded($"fake_re_{Guid.NewGuid():N}");

                stored = new StoredRefund(providerPaymentId, amount, currency, decided);
                _refunds.Add(refundId, stored);
            }
            else if (stored.ProviderPaymentId != providerPaymentId ||
                     stored.Amount != amount ||
                     stored.Currency != currency)
            {
                throw new PaymentProviderProtocolException(
                    $"Refund '{refundId}' exists with other parameters.");
            }

            result = stored.Result;
        }

        if (fault is { AfterDecision: true })
            throw fault.Exception;

        return result;
    }

    private sealed record StoredRefund(
        string ProviderPaymentId,
        decimal Amount,
        string Currency,
        PaymentProviderRefundResult Result);

    private sealed record RefundFault(Exception Exception, bool AfterDecision);
}
