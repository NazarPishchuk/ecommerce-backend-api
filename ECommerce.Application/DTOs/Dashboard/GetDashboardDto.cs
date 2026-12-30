using ECommerce.Application.Dashboard;

namespace ECommerce.Application.DTOs.Dashboard;

/// <summary>Amounts are in EUR, calculated from the order snapshots.</summary>
public sealed record GetDashboardDto(
    DashboardPeriodDto Period,
    DashboardCurrentStateDto Current);

/// <summary>The UTC days <see cref="From"/> to <see cref="To"/>, both included.</summary>
/// <param name="GrossRevenue">Orders paid in the period, whatever was refunded later.</param>
/// <param name="RefundedAmount">Refunds that succeeded in the period, also of older orders.</param>
/// <param name="Daily">Every day of the period in ascending order, also days without sales.</param>
public sealed record DashboardPeriodDto(
    int Days,
    DateOnly From,
    DateOnly To,
    decimal GrossRevenue,
    int PaidOrders,
    decimal RefundedAmount,
    IReadOnlyList<DailySales> Daily);

/// <param name="OutOfStockProducts">Products without stock, in any status.</param>
/// <param name="BannedSellers">Banned users, also those without a store.</param>
/// <param name="SellerOrdersAwaitingConfirmation">
/// Pending seller orders of paid, active orders.
/// </param>
public sealed record DashboardCurrentStateDto(
    ProductStatusCountsDto Products,
    int OutOfStockProducts,
    int Stores,
    int BannedSellers,
    int SellerOrdersAwaitingConfirmation,
    int PendingRefunds,
    int FailedRefunds);

/// <summary>Each product is counted once; a blocked product only as blocked.</summary>
public sealed record ProductStatusCountsDto(int Active, int Inactive, int Blocked);
