namespace ECommerce.PaymentService.Domain;

/// <summary>
/// <see cref="Pending"/> is stored before the provider is called and keeps
/// the amount reserved. <see cref="Succeeded"/> and <see cref="Failed"/> are
/// final; only a failure releases the reserved amount.
/// </summary>
public enum RefundStatus
{
    Pending = 0,
    Succeeded = 1,
    Failed = 2
}
