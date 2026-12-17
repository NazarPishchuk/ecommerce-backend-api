using ECommerce.Domain.Enums;

namespace ECommerce.Application.DTOs.Orders.Customer;

public class GetSellerOrderDto
{
    public int Id { get; set; }
    public int? SellerProfileId { get; set; }
    public string StoreName { get; set; } = null!;
    public SellerOrderStatus Status { get; set; }

    /// <summary>Refund of this seller order (None unless it was rejected after payment).</summary>
    public SellerOrderRefundStatus RefundStatus { get; set; }

    /// <summary>When the refund succeeded.</summary>
    public DateTimeOffset? RefundedAtUtc { get; set; }

    /// <summary>Refund id, as known to PaymentService (null unless a refund was requested).</summary>
    public Guid? RefundId { get; set; }

    public IReadOnlyList<GetOrderItemDto> OrderItems { get; set; }
        = new List<GetOrderItemDto>();
}