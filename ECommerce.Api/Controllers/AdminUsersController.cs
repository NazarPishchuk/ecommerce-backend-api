using ECommerce.Application.Authorization;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Users;
using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.Api.Controllers;

[Route("api/admin/users")]
[Authorize(Roles = AppRoles.Admin)]
[ApiController]
public class AdminUsersController(IAdminUserService userService) : ApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResult<GetAdminUserDto>>> GetAllAsync(
        [FromQuery] GetAdminUsersQuery query,
        CancellationToken cancellationToken)
    {
        var result = await userService.GetAllAsync(query, cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }
}
