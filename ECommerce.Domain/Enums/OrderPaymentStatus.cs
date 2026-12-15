namespace ECommerce.Domain.Enums;

/// <summary>
/// Financial state of an order. Independent of <see cref="OrderStatus"/>,
/// which tracks fulfilment.
/// </summary>
public enum OrderPaymentStatus
{
    Unpaid,
    PaymentPending,
    Paid,
    PartiallyRefunded,
    Refunded
}
