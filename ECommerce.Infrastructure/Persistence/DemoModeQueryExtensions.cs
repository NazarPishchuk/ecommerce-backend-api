using ECommerce.Application.Interfaces;
using ECommerce.Infrastructure.Identity;
using ECommerce.Infrastructure.Persistence.Seeding;

namespace ECommerce.Infrastructure.Persistence;

public static class DemoModeQueryExtensions
{
    /// <summary>
    /// The users an admin may find by email or name. In demo mode only the demo
    /// accounts: a match would reveal the data that AdminUserDataReader masks.
    /// </summary>
    public static IQueryable<ApplicationUser> WherePersonalDataIsSearchable(
        this IQueryable<ApplicationUser> users,
        IDemoMode demoMode)
    {
        if (!demoMode.IsEnabled)
            return users;

        var demoUserIds = DemoAccounts.All.Select(account => account.UserId).ToList();

        return users.Where(user => demoUserIds.Contains(user.Id));
    }
}
