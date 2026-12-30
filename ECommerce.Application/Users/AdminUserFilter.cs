namespace ECommerce.Application.Users;

/// <summary>
/// A validated admin user query: <see cref="Search"/> is trimmed and not
/// empty, and a missing value means no filter.
/// </summary>
public sealed record AdminUserFilter(
    string? Search,
    bool? SellerBanned)
{
    /// <summary>The maximum length of an email address.</summary>
    public const int MaxSearchLength = 256;
}
