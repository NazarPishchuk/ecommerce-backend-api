using System.Globalization;
using ECommerce.Application.Dashboard;
using ECommerce.Application.DTOs.Dashboard;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Dashboard;

/// <summary>
/// The sales period of the admin dashboard. Every test moves the clock far
/// ahead, so its period holds only its own payments and refunds.
/// </summary>
public sealed class AdminDashboardTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    /// <summary>Starts a period without sales. Returns today at 00:00 UTC.</summary>
    private DateTimeOffset StartNewPeriod()
    {
        Host.Clock.Advance(TimeSpan.FromDays(200));

        return new DateTimeOffset(Host.Clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
    }

    private async Task<PaidOrder> CreateOrderPaidAtAsync(
        DateTimeOffset paidAtUtc,
        params int[] cartQuantities)
    {
        var order = await Host.CreatePaidOrderAsync(100, cartQuantities);

        await Host.QueryAsync(db => db.Orders
            .Where(row => row.Id == order.OrderId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                row => row.PaidAtUtc,
                paidAtUtc)));

        return order;
    }

    private async Task<DashboardPeriodDto> GetPeriodAsync(int days)
    {
        var result = await Host.RunAsync<IDashboardService, Result<GetDashboardDto>>(
            service => service.GetAsync(days, CancellationToken.None));

        Assert.True(result.IsSuccess, result.Error?.Message);

        return result.Value!.Period;
    }

    [Fact]
    public async Task Period_CountsPaidOrdersGross_RefundsSeparately_AndListsDaysWithoutSales()
    {
        var today = StartNewPeriod();
        var twoDaysAgo = today.AddDays(-2).AddHours(10);

        // 30 + 20 EUR, of which 20 are refunded today, and 10 EUR.
        var order = await CreateOrderPaidAtAsync(twoDaysAgo, 3, 2);
        await CreateOrderPaidAtAsync(twoDaysAgo.AddHours(5), 1);
        await Host.CreateOrderAsync(); // Never paid.

        var refunded = order.SellerOrders[1];
        Assert.True((await Host.RejectAsync(refunded.Id, refunded.SellerId)).IsSuccess);
        var refund = await Host.GetRefundRequestAsync(order, refunded);
        await Host.PublishAsync(ApiTestHost.RefundSucceededFor(refund, today.AddMinutes(1).UtcDateTime));

        var period = await GetPeriodAsync(7);

        Assert.Equal(60m, period.GrossRevenue);
        Assert.Equal(2, period.PaidOrders);
        // As text, because decimals compare equal whatever their scale.
        Assert.Equal("20.00", period.RefundedAmount.ToString(CultureInfo.InvariantCulture));

        var lastDay = DateOnly.FromDateTime(today.UtcDateTime);
        Assert.Equal(
            Enumerable.Range(0, 7).Select(offset => offset == 4
                ? new DailySales(lastDay.AddDays(-2), 60m, 2)
                : new DailySales(lastDay.AddDays(offset - 6), 0m, 0)),
            period.Daily);
    }

    [Fact]
    public async Task Period_IncludesTheFirstAndTheLastMoment_AndNothingOutside()
    {
        var today = StartNewPeriod();
        var start = today.AddDays(-6);
        var end = today.AddDays(1);

        await CreateOrderPaidAtAsync(start.AddTicks(-1), 1);
        // The same moment with another offset is still the first UTC day.
        await CreateOrderPaidAtAsync(start.ToOffset(TimeSpan.FromHours(-5)), 2);
        await CreateOrderPaidAtAsync(end.AddTicks(-1), 3);
        await CreateOrderPaidAtAsync(end, 4);

        var period = await GetPeriodAsync(7);

        Assert.Equal(50m, period.GrossRevenue);
        Assert.Equal(2, period.PaidOrders);
        Assert.Equal(DateOnly.FromDateTime(start.UtcDateTime), period.From);
        Assert.Equal(DateOnly.FromDateTime(today.UtcDateTime), period.To);
        Assert.Equal(new DailySales(period.From, 20m, 1), period.Daily[0]);
        Assert.Equal(new DailySales(period.To, 30m, 1), period.Daily[^1]);
        Assert.Equal(7, period.Daily.Count);
    }
}
