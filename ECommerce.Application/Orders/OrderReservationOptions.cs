namespace ECommerce.Application.Orders;

public sealed class OrderReservationOptions
{
    public const string SectionName = "Orders:Reservation";

    /// <summary>
    /// How long stock stays reserved for an order after checkout. Paying
    /// does not extend it.
    /// </summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Extra time before an expired order with a payment in progress is
    /// cancelled, so that a payment accepted just before the deadline can
    /// still be reported. Unpaid orders are cancelled at the deadline.
    /// </summary>
    public TimeSpan PaymentPendingGracePeriod { get; set; } = TimeSpan.FromMinutes(2);
}
