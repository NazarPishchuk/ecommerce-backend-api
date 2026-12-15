
using ECommerce.FakePaymentProvider.Entities;

public class PaymentSessionStore(TimeProvider timeProvider) : IPaymentSessionStore
{
    private readonly Dictionary<Guid, PaymentSession> _byPaymentId = new();
    private readonly Dictionary<string, PaymentSession> _bySessionId = new();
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
}
