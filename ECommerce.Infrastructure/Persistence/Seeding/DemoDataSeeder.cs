using System.Security.Cryptography;
using ECommerce.Application.Authorization;
using ECommerce.Domain.Entities;
using ECommerce.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ECommerce.Infrastructure.Persistence.Seeding;

/// <summary>
/// Creates the missing <see cref="DemoAccounts"/>. Never changes an existing
/// user, whether a demo account or an unrelated user with the same email.
/// Sends no confirmation email and writes no outbox message.
/// </summary>
public sealed class DemoDataSeeder(
    ECommerceDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    IOptions<DemoDataOptions> options,
    ILogger<DemoDataSeeder> logger)
{
    private readonly string _password = options.Value.Password;

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        foreach (var account in DemoAccounts.All)
        {
            // Created by an earlier run. Later changes, such as a new
            // password, a deleted store or a ban, are kept.
            if (await userManager.FindByIdAsync(account.UserId) is not null)
                continue;

            // The user name of every account is its email.
            if (await userManager.FindByEmailAsync(account.Email) is not null ||
                await userManager.FindByNameAsync(account.Email) is not null)
            {
                logger.LogWarning(
                    "Demo account {Email} was not created: another user already has this email.",
                    account.Email);
                continue;
            }

            await CreateAsync(account, cancellationToken);

            logger.LogInformation("Demo account {Email} was created.", account.Email);
        }
    }

    // One transaction, so an account is stored completely or not at all.
    private async Task CreateAsync(DemoAccount account, CancellationToken cancellationToken)
    {
        await using var transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var user = new ApplicationUser
        {
            Id = account.UserId,
            UserName = account.Email,
            Email = account.Email,
            EmailConfirmed = true,
            FirstName = account.FirstName,
            LastName = account.LastName
        };

        var password = account.IsAdmin ? CreateUnknownPassword() : _password;

        EnsureSucceeded(await userManager.CreateAsync(user, password), account);

        string[] roles = account switch
        {
            { IsAdmin: true } => [AppRoles.Admin],
            { Store: null } => [AppRoles.Customer],
            _ => [AppRoles.Customer, AppRoles.Seller]
        };

        EnsureSucceeded(await userManager.AddToRolesAsync(user, roles), account);

        // Registration creates the cart too; the cart service requires one.
        if (roles.Contains(AppRoles.Customer))
            dbContext.Carts.Add(new Cart { UserId = user.Id });

        if (account.Store is { } store)
        {
            dbContext.SellerProfiles.Add(new SellerProfile
            {
                UserId = user.Id,
                StoreName = store.Name,
                Description = store.Description,
                CreatedAt = DateTime.UtcNow
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// A random password that is stored nowhere, so nobody can sign in with
    /// it. The prefix satisfies the character rules of Identity.
    /// </summary>
    private static string CreateUnknownPassword() =>
        "Aa1!" + RandomNumberGenerator.GetHexString(64);

    private static void EnsureSucceeded(IdentityResult result, DemoAccount account)
    {
        if (result.Succeeded)
            return;

        var errors = string.Join("; ", result.Errors.Select(error => error.Description));

        throw new InvalidOperationException(
            $"Failed to seed demo account {account.Email}: {errors}");
    }
}
