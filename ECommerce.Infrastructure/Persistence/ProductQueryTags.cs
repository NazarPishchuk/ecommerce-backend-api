namespace ECommerce.Infrastructure.Persistence;

/// <summary>
/// Query tags (SQL comments) of product queries. They do not change the SQL
/// semantics; they let diagnostics and tests recognize the commands.
/// </summary>
public static class ProductQueryTags
{
    /// <summary>The count and page queries of the public catalog.</summary>
    public const string Catalog = "Product.Catalog";
}
