using ECommerce.PaymentService.Domain;

namespace ECommerce.PaymentService.DTOs;

/// <summary>
/// Current state of one payment attempt. <see cref="PaymentUrl"/> is set
/// only while the payment is <see cref="PaymentStatus.Pending"/>.
/// </summary>
public record CreatePaymentResultDto(
    Guid PaymentId,
    PaymentStatus Status,
    string? PaymentUrl);
