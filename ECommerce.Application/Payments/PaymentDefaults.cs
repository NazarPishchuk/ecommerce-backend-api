namespace ECommerce.Application.Payments;

public static class PaymentDefaults
{
    /// <summary>
    /// The only currency the marketplace accepts. Orders do not store a
    /// currency of their own.
    /// </summary>
    public const string Currency = "EUR";
}
