using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Users;
using ECommerce.Application.Users;

namespace ECommerce.Application.Interfaces;

public interface IAdminUserRepository
{
    /// <summary>
    /// A page of all users, newest first. The items carry no email or names:
    /// those come from <see cref="IAdminUserDataReader"/>.
    /// </summary>
    Task<PagedResult<GetAdminUserDto>> GetPageAsync(
        AdminUserFilter filter,
        PageRequest page,
        CancellationToken cancellationToken);
}
