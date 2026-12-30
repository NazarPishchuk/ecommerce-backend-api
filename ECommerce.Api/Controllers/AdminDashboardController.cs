using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Dashboard;
using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.Api.Controllers;

[Route("api/admin/dashboard")]
[Authorize(Roles = AppRoles.Admin)]
[ApiController]
public class AdminDashboardController(IDashboardService dashboardService) : ApiControllerBase
{
    /// <summary>Sales of the last 7, 30 (default) or 90 UTC days and the current state.</summary>
    [HttpGet]
    public async Task<ActionResult<GetDashboardDto>> GetAsync(
        [FromQuery] int? days,
        CancellationToken cancellationToken)
    {
        var result = await dashboardService.GetAsync(days, cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }
}
