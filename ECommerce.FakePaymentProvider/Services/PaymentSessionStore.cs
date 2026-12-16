
using ECommerce.FakePaymentProvider.Configuration;
using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using Microsoft.Extensions.Options;

public class PaymentSessionStore(
    TimeProvider timeProvider,
    IOptions<FakeProviderOptions>? options = null) : IPaymentSessionStore
{
    private readonly Dictionary<Guid, PaymentSession> _byPaymentId = new();
    private readonly Dictionary<string, PaymentSession> _bySessionId = new();
    private readonly Dictionary<Guid, ProviderRefund> _refundsById = new();
    private readonly Dictionary<string, List<ProviderRefund>> _refundsBySession = new();
    private readonly object _gate = new();

    public SessionCreation GetOrCreate(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc)
    {
        lock (_gate)
        {
            if (_byPaymentId.TryGetValue(paymentId, out var existing))
            {
                if (existing.Amount != amount ||
                    existing.Currency != currency ||
                    existing.ExpiresAtUtc != expiresAtUtc)
                {
                    return new SessionCreation(
                        SessionCreationStatus.ParametersMismatch,
                        null);
                }

                return new SessionCreation(
                    SessionCreationStatus.Existing,
                    existing);
            }

            var now = timeProvider.GetUtcNow();

            if (now >= expiresAtUtc)
            {
                return new SessionCreation(
                    SessionCreationStatus.Expired,
                    null);
            }

            var session = new PaymentSession
            {
                PaymentId = paymentId,
                Amount = amount,
                Currency = currency,
                ExpiresAtUtc = expiresAtUtc,
                CreatedAt = now.UtcDateTime
            };

            _byPaymentId.Add(paymentId, session);
            _bySessionId.Add(session.Id, session);

            return new SessionCreation(
                SessionCreationStatus.Created,
                session);
        }
    }

    public PaymentSession? GetById(string id)
    {
        lock (_gate)
        {
            return _bySessionId.GetValueOrDefault(id);
        }
    }

    /// <summary>
    /// Decides a refund synchronously and stores it, or returns the stored
    /// refund with the same id. Runs under the store lock, so concurrent
    /// refunds of one session cannot together exceed its amount, and a
    /// refund id is decided only once. The session status is read under the
    /// session lock (lock order: store, then session).
    /// </summary>
    public RefundRequestOutcome RequestRefund(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency)
    {
        lock (_gate)
        {
            if (_refundsById.TryGetValue(refundId, out var existing))
            {
                if (existing.ProviderPaymentId != providerPaymentId ||
                    existing.Amount != amount ||
                    existing.Currency != currency)
                {
                    return new RefundRequestOutcome(
                        RefundRequestStatus.ParametersMismatch,
                        null);
                }

                return new RefundRequestOutcome(
                    RefundRequestStatus.Existing,
                    existing);
            }

            if (!_bySessionId.TryGetValue(providerPaymentId, out var session))
            {
                return new RefundRequestOutcome(
                    RefundRequestStatus.PaymentNotFound,
                    null);
            }

            FakePaymentStatus sessionStatus;

            lock (session)
            {
                sessionStatus = session.Status;
            }

            var refunds = _refundsBySession.GetValueOrDefault(session.Id) ?? [];

            var failureCode = DecideFailure(
                session,
                sessionStatus,
                refunds,
                amount,
                currency);

            var refund = new ProviderRefund
            {
                RefundId = refundId,
                ProviderPaymentId = session.Id,
                Amount = amount,
                Currency = currency,
                Status = failureCode is null
                    ? ProviderRefundStatus.Succeeded
                    : ProviderRefundStatus.Failed,
                FailureCode = failureCode,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            };

            _refundsById.Add(refundId, refund);
            refunds.Add(refund);
            _refundsBySession[session.Id] = refunds;

            return new RefundRequestOutcome(
                RefundRequestStatus.Created,
                refund);
        }
    }

    public IReadOnlyList<ProviderRefund> GetRefunds(string providerPaymentId)
    {
        lock (_gate)
        {
            return _refundsBySession.TryGetValue(providerPaymentId, out var refunds)
                ? refunds.ToList()
                : [];
        }
    }

    private string? DecideFailure(
        PaymentSession session,
        FakePaymentStatus sessionStatus,
        List<ProviderRefund> refunds,
        decimal amount,
        string currency)
    {
        if (sessionStatus != FakePaymentStatus.Succeeded)
            return RefundFailureCodes.PaymentNotSucceeded;

        if (currency != session.Currency)
            return RefundFailureCodes.CurrencyMismatch;

        var refunded = refunds
            .Where(refund => refund.Status == ProviderRefundStatus.Succeeded)
            .Sum(refund => refund.Amount);

        if (refunded + amount > session.Amount)
            return RefundFailureCodes.ExceedsRefundableAmount;

        if (options?.Value.Refunds.DeclinedAmount == amount)
            return RefundFailureCodes.Declined;

        return null;
    }
}
