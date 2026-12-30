using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Users;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IAdminUserService
{
    /// <summary>
    /// A page of all users. Fails with a validation error if a query
    /// parameter is invalid.
    /// </summary>
    Task<Result<PagedResult<GetAdminUserDto>>> GetAllAsync(
        GetAdminUsersQuery query,
        CancellationToken cancellationToken);
}
