namespace ECommerce.Application.Common;

/// <summary>
/// One page of a list: the items of <see cref="Page"/> and the totals of
/// the whole (filtered) list. A page past the end has no items but the
/// same totals.
/// </summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount)
{
    /// <summary>0 when the list is empty.</summary>
    public int TotalPages =>
        (int)((TotalCount + (long)PageSize - 1) / PageSize);
}
