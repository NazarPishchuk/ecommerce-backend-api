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

    /// <summary>
    /// Refunds <paramref name="amount"/> of the succeeded session
    /// <paramref name="providerPaymentId"/>, idempotently by
    /// <paramref name="refundId"/>. The refund is decided at once and stored
    /// as succeeded or failed; a repeated request returns it unchanged.
    /// </summary>
    RefundRequestOutcome RequestRefund(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency);

    /// <summary>All refunds stored for a session, in creation order.</summary>
    IReadOnlyList<ProviderRefund> GetRefunds(string providerPaymentId);
}
