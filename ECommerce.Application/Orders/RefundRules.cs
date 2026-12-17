using ECommerce.Domain.Enums;

namespace ECommerce.Application.Orders;

/// <summary>
/// Pure rules of seller order refunds: which refund status transitions are
/// allowed, and the order's payment status derived from what has actually
/// been refunded. Only succeeded refunds count; a pending or failed refund
/// never changes the payment status.
/// </summary>
public static class RefundRules
{
    /// <summary>
    /// Whether a seller order's refund may move from <paramref name="from"/>
    /// to <paramref name="to"/>. <c>None → Pending</c> happens only together
    /// with the rejection; a final status never changes.
    /// </summary>
    public static bool CanTransition(SellerOrderRefundStatus from, SellerOrderRefundStatus to) =>
        (from, to) switch
        {
            (SellerOrderRefundStatus.None, SellerOrderRefundStatus.Pending) => true,
            (SellerOrderRefundStatus.Pending, SellerOrderRefundStatus.Succeeded) => true,
            (SellerOrderRefundStatus.Pending, SellerOrderRefundStatus.Failed) => true,
            _ => false
        };

    /// <summary>
    /// The payment status of a paid order of <paramref name="paidAmount"/>
    /// after <paramref name="refundedAmount"/> was refunded successfully.
    /// Refunding more than was paid is an invariant violation.
    /// </summary>
    public static OrderPaymentStatus PaymentStatusFor(decimal paidAmount, decimal refundedAmount)
    {
        if (paidAmount <= 0m)
            throw new ArgumentOutOfRangeException(nameof(paidAmount), paidAmount, "The paid amount must be positive.");

        if (refundedAmount < 0m)
            throw new ArgumentOutOfRangeException(nameof(refundedAmount), refundedAmount, "The refunded amount cannot be negative.");

        if (refundedAmount > paidAmount)
        {
            throw new InvalidOperationException(
                $"Refunded amount {refundedAmount} exceeds the paid amount {paidAmount}.");
        }

        if (refundedAmount == 0m)
            return OrderPaymentStatus.Paid;

        return refundedAmount == paidAmount
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
    }

    /// <summary>Payment statuses in which a seller may still confirm or reject.</summary>
    public static readonly IReadOnlyList<OrderPaymentStatus> SellerActionablePaymentStatuses =
        [OrderPaymentStatus.Paid, OrderPaymentStatus.PartiallyRefunded];

    /// <summary>Payment statuses in which sellers see the order at all.</summary>
    public static readonly IReadOnlyList<OrderPaymentStatus> SellerVisiblePaymentStatuses =
        [OrderPaymentStatus.Paid, OrderPaymentStatus.PartiallyRefunded, OrderPaymentStatus.Refunded];
}
