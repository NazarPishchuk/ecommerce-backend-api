namespace ECommerce.Application.Dashboard;

/// <summary>Orders paid on one UTC day.</summary>
public sealed record DailySales(DateOnly Date, decimal Revenue, int PaidOrders);
