using ECommerce.Domain.Enums;

namespace ECommerce.Domain.Entities;

public class SellerOrder
{
    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;

    public int? SellerProfileId { get; set; }
    public SellerProfile? SellerProfile { get; set; }

    public string StoreName { get; set; } = null!;

    public SellerOrderStatus Status { get; set; }

    /// <summary>
    /// Idempotency key of this seller order's refund, generated once when a
    /// paid seller order is rejected. It is the refund id in PaymentService
    /// and at the payment provider, and correlates the outcome events.
    /// </summary>
    public Guid? RefundId { get; set; }

    public SellerOrderRefundStatus RefundStatus { get; set; }

    /// <summary>When the provider completed the refund (set only when it succeeded).</summary>
    public DateTimeOffset? RefundedAtUtc { get; set; }

    public ICollection<OrderItem> OrderItems { get; set; }
        = new List<OrderItem>();
}
