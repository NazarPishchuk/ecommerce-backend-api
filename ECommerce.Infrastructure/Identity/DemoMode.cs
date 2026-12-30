using ECommerce.Application.Interfaces;
using ECommerce.Infrastructure.Persistence.Seeding;
using Microsoft.Extensions.Options;

namespace ECommerce.Infrastructure.Identity;

/// <remarks>
/// Program.cs binds the options only if demo data is enabled; otherwise they
/// keep their defaults, so demo mode is off.
/// </remarks>
public sealed class DemoMode(IOptions<DemoDataOptions> options) : IDemoMode
{
    // Exact names: nothing is parsed, so a number is never an account.
    private static readonly Dictionary<string, DemoAccount> AccountsByName =
        new(StringComparer.Ordinal)
        {
            ["customer"] = DemoAccounts.Customer,
            ["techSeller"] = DemoAccounts.TechSeller,
            ["fashionSeller"] = DemoAccounts.FashionSeller,
            ["homeSeller"] = DemoAccounts.HomeSeller,
            ["admin"] = DemoAccounts.Admin
        };

    public bool IsEnabled { get; } = options.Value.Enabled;

    public string? FindUserId(string? accountName) =>
        IsEnabled && accountName is not null
            ? AccountsByName.GetValueOrDefault(accountName)?.UserId
            : null;

    public bool AllowsSessionOf(string userId) =>
        IsEnabled || userId != DemoAccounts.Admin.UserId;
}
