namespace ECommerce.PaymentService.Providers;

public interface IPaymentProvider
{
    /// <summary>
    /// Creates the provider session of <paramref name="paymentId"/> or
    /// returns the existing one. The provider is idempotent by payment id.
    /// </summary>
    Task<PaymentProviderResult> CreatePaymentAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Refunds <paramref name="amount"/> of the provider payment
    /// <paramref name="providerPaymentId"/>. The provider is idempotent by
    /// <paramref name="refundId"/>: repeating the call returns the stored
    /// refund and never refunds twice. Returns only an authoritative final
    /// result that matches the request; anything else is thrown.
    /// </summary>
    Task<PaymentProviderRefundResult> RefundAsync(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default);
}
