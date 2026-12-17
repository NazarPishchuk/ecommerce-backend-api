using ECommerce.PaymentService.DTOs;

namespace ECommerce.PaymentService.Services;

public interface IRefundService
{
    /// <summary>
    /// Refunds <paramref name="amount"/> of a succeeded payment, idempotently
    /// by <paramref name="refundId"/>. The refund is stored as pending before
    /// the provider is called; an unclear provider outcome keeps it pending
    /// (and the amount reserved) until a repeated request resolves it.
    /// A request beyond the refundable amount is stored as a Failed refund
    /// without calling the provider. Every first terminal status writes its
    /// <c>RefundSucceeded</c>/<c>RefundFailed</c> outbox message atomically.
    /// </summary>
    Task<RefundRequestResult> RequestRefundAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default);

    /// <summary>Reads a refund of the payment without calling the provider.</summary>
    Task<RefundDto?> GetRefundAsync(
        Guid paymentId,
        Guid refundId,
        CancellationToken cancellationToken = default);
}
