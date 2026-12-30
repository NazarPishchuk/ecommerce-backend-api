using ECommerce.Application.Dashboard;
using ECommerce.Application.DTOs.Dashboard;

namespace ECommerce.Application.Interfaces;

/// <summary>
/// Read-only totals of the admin dashboard, calculated in the database.
/// Periods include <c>from</c> and exclude <c>to</c>.
/// </summary>
public interface IDashboardRepository
{
    /// <summary>Paid orders per UTC day of payment; days without any are missing.</summary>
    Task<IReadOnlyList<DailySales>> GetDailySalesAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);

    /// <summary>The amount of the refunds that succeeded in the period.</summary>
    Task<decimal> GetRefundedAmountAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);

    Task<DashboardCurrentStateDto> GetCurrentStateAsync(
        CancellationToken cancellationToken);
}
