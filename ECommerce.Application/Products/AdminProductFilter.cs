namespace ECommerce.Application.Products;

/// <summary>
/// The groups do not overlap: a blocked product is only
/// <see cref="Blocked"/>, whether or not its seller had it active.
/// </summary>
public enum AdminProductStatus
{
    Active,
    Inactive,
    Blocked
}

/// <summary>
/// A validated admin product query: <see cref="Search"/> is trimmed and not
/// empty, and a missing value means no filter.
/// </summary>
public sealed record AdminProductFilter(
    string? Search,
    int? CategoryId,
    int? SellerProfileId,
    AdminProductStatus? Status);
