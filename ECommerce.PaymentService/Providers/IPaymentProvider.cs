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
}
