using ECommerce.Domain.Enums;

namespace ECommerce.Application.Orders;

/// <summary>
/// A validated admin order query; a missing value means no filter. A search
/// matches the customer's email address (<see cref="EmailSearch"/>) or, if it
/// is a number, also the order with exactly that id (<see cref="OrderId"/>).
/// </summary>
public sealed record AdminOrderFilter(
    OrderStatus? Status,
    OrderPaymentStatus? PaymentStatus,
    string? EmailSearch,
    int? OrderId)
{
    /// <summary>The maximum length of an email address.</summary>
    public const int MaxSearchLength = 256;
}
