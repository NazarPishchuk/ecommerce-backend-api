namespace ECommerce.Application.Orders;

public sealed class OrderReservationOptions
{
    public const string SectionName = "Orders:Reservation";

    /// <summary>
    /// How long stock stays reserved for an order after checkout. Paying
    /// does not extend it.
    /// </summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(30);
}
