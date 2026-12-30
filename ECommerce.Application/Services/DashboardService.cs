using ECommerce.Application.Dashboard;
using ECommerce.Application.DTOs.Dashboard;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;

namespace ECommerce.Application.Services;

public class DashboardService(
    IDashboardRepository dashboardRepository,
    TimeProvider timeProvider) : IDashboardService
{
    private const int DefaultDays = 30;

    public async Task<Result<GetDashboardDto>> GetAsync(
        int? days,
        CancellationToken cancellationToken)
    {
        var periodDays = days ?? DefaultDays;

        if (periodDays is not (7 or 30 or 90))
        {
            return Result<GetDashboardDto>.Failure(new Error(
                "Dashboard.InvalidDays",
                ErrorType.Validation,
                "Days must be 7, 30 or 90."));
        }

        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var firstDay = today.AddDays(1 - periodDays);

        var from = StartOfDay(firstDay);
        var to = StartOfDay(today.AddDays(1));

        var sales = await dashboardRepository.GetDailySalesAsync(from, to, cancellationToken);
        var refundedAmount = await dashboardRepository.GetRefundedAmountAsync(from, to, cancellationToken);
        var currentState = await dashboardRepository.GetCurrentStateAsync(cancellationToken);

        var salesByDate = sales.ToDictionary(day => day.Date);

        var daily = Enumerable.Range(0, periodDays)
            .Select(offset => firstDay.AddDays(offset))
            .Select(date => salesByDate.GetValueOrDefault(date) ?? new DailySales(date, 0m, 0))
            .ToList();

        return Result<GetDashboardDto>.Success(new GetDashboardDto(
            new DashboardPeriodDto(
                periodDays,
                firstDay,
                today,
                daily.Sum(day => day.Revenue),
                daily.Sum(day => day.PaidOrders),
                refundedAmount,
                daily),
            currentState));
    }

    private static DateTimeOffset StartOfDay(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
