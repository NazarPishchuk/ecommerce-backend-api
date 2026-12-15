using ECommerce.PaymentService.DTOs;

namespace ECommerce.PaymentService.Services;

public interface IPaymentService
{
    Task<PaymentCreationResult> CreatePaymentAsync(
        Guid paymentId,
        int orderId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default);

    Task<GetPaymentDto?> GetPaymentAsync(
        Guid paymentId,
        CancellationToken cancellationToken = default);
}
