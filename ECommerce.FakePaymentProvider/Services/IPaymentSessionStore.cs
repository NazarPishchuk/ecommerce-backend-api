using ECommerce.FakePaymentProvider.Entities;

public interface IPaymentSessionStore
{
    /// <summary>
    /// Returns the session of <paramref name="paymentId"/> or creates it.
    /// An existing session is returned as it is, even after its deadline;
    /// a new one is created only before <paramref name="expiresAtUtc"/>.
    /// <paramref name="returnUrl"/> is stored on a new session only and is
    /// not compared with an existing one.
    /// </summary>
    Task<SessionCreation> GetOrCreateAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        string? returnUrl,
        CancellationToken cancellationToken);

    Task<PaymentSession?> GetByIdAsync(
        string id,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves a pending session to its terminal status and commits it. A
    /// successful payment at or after the deadline fails the session instead.
    /// A terminal session never changes. The returned session is the
    /// committed state; no transaction is open when this method returns.
    /// </summary>
    Task<SessionCompletion> CompleteAsync(
        string id,
        bool succeeded,
        CancellationToken cancellationToken);

    /// <summary>
    /// Refunds <paramref name="amount"/> of the succeeded session
    /// <paramref name="providerPaymentId"/>, idempotently by
    /// <paramref name="refundId"/>. The refund is decided at once and stored
    /// as succeeded or failed; a repeated request returns it unchanged.
    /// </summary>
    Task<RefundRequestOutcome> RequestRefundAsync(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken);
}
