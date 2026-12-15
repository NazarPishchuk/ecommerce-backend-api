using ECommerce.Domain.Enums;

namespace ECommerce.Domain.Entities;

public class Order
{
    public int Id { get; set; }

    public string UserId { get; set; } = null!;

    public OrderStatus Status { get; set; }

    public OrderPaymentStatus PaymentStatus { get; set; }

    public decimal TotalAmount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Stock is reserved for the order until this moment. Payment cannot be
    /// started or retried afterwards.
    /// </summary>
    public DateTimeOffset ReservationExpiresAtUtc { get; set; }

    /// <summary>
    /// Id of the payment attempt in progress (set while the order is
    /// <see cref="OrderPaymentStatus.PaymentPending"/>) or of the attempt
    /// that succeeded.
    /// </summary>
    public Guid? PaymentAttemptId { get; set; }

    /// <summary>
    /// Id of the payment that succeeded.
    /// </summary>
    public Guid? PaymentId { get; set; }

    public DateTimeOffset? PaidAtUtc { get; set; }

    public ICollection<SellerOrder> SellerOrders { get; set; }
        = new List<SellerOrder>();
}
