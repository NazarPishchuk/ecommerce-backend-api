using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Users;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Users;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class AdminUserRepository(
    ECommerceDbContext dbContext,
    IDemoMode demoMode) : IAdminUserRepository
{
    public Task<PagedResult<GetAdminUserDto>> GetPageAsync(
        AdminUserFilter filter,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Users.AsNoTracking();

        // The full name also covers the first and the last name.
        if (filter.Search is { } search)
            query = query
                .WherePersonalDataIsSearchable(demoMode)
                .Where(user =>
                    user.Email!.Contains(search) ||
                    (user.FirstName + " " + user.LastName).Contains(search));

        if (filter.SellerBanned is { } sellerBanned)
            query = query.Where(user => user.IsSellerBanned == sellerBanned);

        return query
            .OrderByDescending(user => user.CreatedAt)
            .ThenByDescending(user => user.Id)
            .Select(user => new GetAdminUserDto
            {
                Id = user.Id,
                Roles = dbContext.UserRoles
                    .Where(userRole => userRole.UserId == user.Id)
                    .Join(
                        dbContext.Roles,
                        userRole => userRole.RoleId,
                        role => role.Id,
                        (_, role) => role.Name!)
                    .OrderBy(name => name)
                    .ToList(),
                IsSellerBanned = user.IsSellerBanned,
                SellerProfileId = dbContext.SellerProfiles
                    .Where(profile => profile.UserId == user.Id)
                    .Select(profile => (int?)profile.Id)
                    .FirstOrDefault()
            })
            .ToPagedResultAsync(page, cancellationToken);
    }
}
