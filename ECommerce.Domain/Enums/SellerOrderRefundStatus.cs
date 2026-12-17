namespace ECommerce.Domain.Enums;

/// <summary>
/// Refund of a rejected seller order. <see cref="None"/> until the seller
/// rejects a paid order; then <see cref="Pending"/> until PaymentService
/// announces the final outcome.
/// </summary>
public enum SellerOrderRefundStatus
{
    None,
    Pending,
    Succeeded,
    Failed
}
