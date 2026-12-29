using ECommerce.Application.Common;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence;

public static class QueryablePagingExtensions
{
    /// <summary>
    /// Counts the rows of <paramref name="query"/> and reads one page of
    /// them, both in the database. The query must already be ordered by a
    /// unique key (last), so that pages neither overlap nor skip rows.
    /// </summary>
    public static async Task<PagedResult<T>> ToPagedResultAsync<T>(
        this IQueryable<T> query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var totalCount = await query.CountAsync(cancellationToken);

        var items = totalCount > page.Skip
            ? await query
                .Skip(page.Skip)
                .Take(page.PageSize)
                .ToListAsync(cancellationToken)
            : [];

        return new PagedResult<T>(items, page.Page, page.PageSize, totalCount);
    }
}
