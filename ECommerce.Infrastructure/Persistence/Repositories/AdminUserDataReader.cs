using ECommerce.Application.Interfaces;
using ECommerce.Application.Users;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class AdminUserDataReader(ECommerceDbContext dbContext) : IAdminUserDataReader
{
    public async Task<IReadOnlyDictionary<string, AdminUserData>> GetByUserIdsAsync(
        IEnumerable<string> userIds,
        CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToArray();

        if (ids.Length == 0)
            return new Dictionary<string, AdminUserData>();

        // One JSON parameter: the seller list is not paged, and a parameter
        // per id could exceed SQL Server's limit.
        return await dbContext.Users
            .AsNoTracking()
            .Where(user => EF.Parameter(ids).Contains(user.Id))
            .Select(user => new { user.Id, user.Email, user.FirstName, user.LastName })
            .ToDictionaryAsync(
                user => user.Id,
                user => new AdminUserData(user.Email!, user.FirstName, user.LastName),
                cancellationToken);
    }
}
