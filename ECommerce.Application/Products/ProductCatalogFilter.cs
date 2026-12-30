namespace ECommerce.Application.Products;

public enum ProductSort
{
    /// <summary>Highest id first (default).</summary>
    Newest,
    PriceAsc,
    PriceDesc,
    Name
}

/// <summary>
/// A validated catalog query: <see cref="Search"/> is trimmed and not
/// empty, prices have at most two decimals (as stored), and a missing
/// value means no filter.
/// </summary>
public sealed record ProductCatalogFilter(
    string? Search,
    int? CategoryId,
    int? SellerProfileId,
    decimal? MinPrice,
    decimal? MaxPrice,
    bool? InStock,
    ProductSort Sort)
{
    /// <summary>The maximum length of a product name.</summary>
    public const int MaxSearchLength = 200;

    /// <summary>The largest price the Price column (decimal(18,2)) can hold.</summary>
    public const decimal MaxStoredPrice = 9_999_999_999_999_999.99m;
}
