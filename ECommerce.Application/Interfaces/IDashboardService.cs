using ECommerce.Application.DTOs.Dashboard;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IDashboardService
{
    /// <summary>
    /// The last <paramref name="days"/> UTC days (7, 30 or 90; 30 if
    /// missing), including today, and the current state of the shop.
    /// </summary>
    Task<Result<GetDashboardDto>> GetAsync(
        int? days,
        CancellationToken cancellationToken);
}
