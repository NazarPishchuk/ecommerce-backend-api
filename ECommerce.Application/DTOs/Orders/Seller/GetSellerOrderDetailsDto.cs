using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Domain.Enums;

namespace ECommerce.Application.DTOs.Orders.Seller;

public class GetSellerOrderDetailsDto
{
    public int Id { get; set; }
    public SellerOrderStatus Status { get; set; }

    /// <summary>Payment state of the parent order (mapped from Order.PaymentStatus).</summary>
    public OrderPaymentStatus OrderPaymentStatus { get; set; }
    public decimal TotalAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Refund of this seller order (None unless it was rejected after payment).</summary>
    public SellerOrderRefundStatus RefundStatus { get; set; }

    /// <summary>When the refund succeeded.</summary>
    public DateTimeOffset? RefundedAtUtc { get; set; }

    public IReadOnlyList<GetOrderItemDto> OrderItems { get; set; }
        = new List<GetOrderItemDto>();
}
