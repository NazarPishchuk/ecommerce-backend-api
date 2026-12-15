using ECommerce.FakePaymentProvider.Entities;

public interface IPaymentSessionStore
{
    /// <summary>
    /// Returns the session of <paramref name="paymentId"/> or creates it.
    /// An existing session is returned as it is, even after its deadline;
    /// a new one is created only before <paramref name="expiresAtUtc"/>.
    /// </summary>
    SessionCreation GetOrCreate(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc);

    PaymentSession? GetById(string id);
}
