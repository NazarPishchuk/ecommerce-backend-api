using ECommerce.Domain.Enums;

namespace ECommerce.Application.DTOs.Orders.Seller;

public class GetSellerOrderListDto
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public SellerOrderStatus Status { get; set; }

    /// <summary>Payment state of the parent order (mapped from Order.PaymentStatus).</summary>
    public OrderPaymentStatus OrderPaymentStatus { get; set; }
    public decimal TotalAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
 