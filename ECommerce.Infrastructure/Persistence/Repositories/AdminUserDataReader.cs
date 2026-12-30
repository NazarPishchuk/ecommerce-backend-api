using System.Globalization;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Users;
using ECommerce.Infrastructure.Persistence.Seeding;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class AdminUserDataReader(
    ECommerceDbContext dbContext,
    IDemoMode demoMode) : IAdminUserDataReader
{
    private const string Mask = "***";

    private static readonly AdminUserData MissingUser = new("unknown", "Unknown", "User");

    public async Task<IReadOnlyDictionary<string, AdminUserData>> GetByUserIdsAsync(
        IEnumerable<string> userIds,
        CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToArray();

        if (ids.Length == 0)
            return new Dictionary<string, AdminUserData>();

        // One JSON parameter: the seller list is not paged, and a parameter
        // per id could exceed SQL Server's limit.
        var users = await dbContext.Users
            .AsNoTracking()
            .Where(user => EF.Parameter(ids).Contains(user.Id))
            .Select(user => new { user.Id, user.Email, user.FirstName, user.LastName })
            .ToDictionaryAsync(
                user => user.Id,
                user => new AdminUserData(user.Email!, user.FirstName, user.LastName),
                cancellationToken);

        return ids.ToDictionary(
            id => id,
            id => users.TryGetValue(id, out var data) ? Protect(id, data) : MissingUser);
    }

    // Anybody can be the demo admin. The id decides, not the email: a real
    // user may have registered the email of a demo account.
    private AdminUserData Protect(string userId, AdminUserData data)
    {
        if (!demoMode.IsEnabled || DemoAccounts.All.Any(account => account.UserId == userId))
            return data;

        return new AdminUserData(
            $"{MaskText(data.Email)}@{Mask}",
            MaskText(data.FirstName),
            MaskText(data.LastName));
    }

    // A text element, so that a surrogate pair is not cut in half.
    private static string MaskText(string value) =>
        StringInfo.GetNextTextElement(value) + Mask;
}
