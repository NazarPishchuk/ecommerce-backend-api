namespace ECommerce.Infrastructure.Persistence;

/// <summary>
/// Query tags (SQL comments) of order commands. They do not change the SQL
/// semantics; they let diagnostics and tests recognize the commands.
/// </summary>
public static class OrderQueryTags
{
    /// <summary>
    /// Update lock on the order row, taken first by every transaction that
    /// changes one of its seller orders or applies a refund outcome.
    /// </summary>
    public const string Lock = "Order.Lock";

    /// <summary>
    /// Units of a product in settled seller orders, read by a stock
    /// adjustment before it locks the product.
    /// </summary>
    public const string SettledUnits = "Order.SettledUnits";
}
