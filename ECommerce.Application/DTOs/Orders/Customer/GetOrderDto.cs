using ECommerce.Domain.Enums;

namespace ECommerce.Application.DTOs.Orders.Customer;

public class GetOrderDto
{
    public int Id { get; set; }
    public OrderStatus Status { get; set; }
    public OrderPaymentStatus PaymentStatus { get; set; }
    public decimal TotalAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ReservationExpiresAtUtc { get; set; }
    public Guid? PaymentId { get; set; }
    public DateTimeOffset? PaidAtUtc { get; set; }

    public IReadOnlyList<GetSellerOrderDto> SellerOrders { get; set; }
        = new List<GetSellerOrderDto>();
}
