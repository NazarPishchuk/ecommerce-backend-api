using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// The database rejects inconsistent seller order refund states and a
/// refund id used twice, whatever code writes them.
/// </summary>
public sealed class SellerOrderRefundConstraintTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const int CheckConstraintViolation = 547;
    private const int UniqueIndexViolation = 2601;

    private async Task<int> SellerOrderIdAsync()
    {
        var (_, orderId) = await Host.CreateOrderAsync();

        return await Host.QueryAsync(db => db.SellerOrders
            .Where(sellerOrder => sellerOrder.OrderId == orderId)
            .Select(sellerOrder => sellerOrder.Id)
            .SingleAsync());
    }

    private Task<int> UpdateAsync(int sellerOrderId, string set) =>
        Host.QueryAsync(db => db.Database.ExecuteSqlRawAsync(
            $"UPDATE SellerOrders SET {set} WHERE Id = {{0}}",
            sellerOrderId));

    [Fact]
    public async Task NewSellerOrder_HasNoRefund()
    {
        var sellerOrderId = await SellerOrderIdAsync();

        var sellerOrder = await Host.QueryAsync(db => db.SellerOrders
            .AsNoTracking()
            .SingleAsync(sellerOrder => sellerOrder.Id == sellerOrderId));

        Assert.Equal(SellerOrderRefundStatus.None, sellerOrder.RefundStatus);
        Assert.Null(sellerOrder.RefundId);
        Assert.Null(sellerOrder.RefundedAtUtc);
    }

    [Theory]
    [InlineData("Status = 'Rejected', RefundStatus = 'Unknown', RefundId = NEWID()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'None', RefundId = NEWID()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'None', RefundedAtUtc = SYSDATETIMEOFFSET()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Pending'")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Pending', RefundId = NEWID(), RefundedAtUtc = SYSDATETIMEOFFSET()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Failed', RefundId = NEWID(), RefundedAtUtc = SYSDATETIMEOFFSET()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Failed'")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Succeeded', RefundId = NEWID()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Succeeded', RefundedAtUtc = SYSDATETIMEOFFSET()")]
    [InlineData("Status = 'Pending', RefundStatus = 'Pending', RefundId = NEWID()")]
    [InlineData("Status = 'Confirmed', RefundStatus = 'Succeeded', RefundId = NEWID(), RefundedAtUtc = SYSDATETIMEOFFSET()")]
    [InlineData("Status = 'Cancelled', RefundStatus = 'Failed', RefundId = NEWID()")]
    public async Task InconsistentRefundState_IsRejectedByTheDatabase(string set)
    {
        var sellerOrderId = await SellerOrderIdAsync();

        var exception = await Assert.ThrowsAsync<SqlException>(() => UpdateAsync(sellerOrderId, set));

        Assert.Equal(CheckConstraintViolation, exception.Number);
    }

    [Theory]
    [InlineData("Status = 'Rejected'")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Pending', RefundId = NEWID()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Failed', RefundId = NEWID()")]
    [InlineData("Status = 'Rejected', RefundStatus = 'Succeeded', RefundId = NEWID(), RefundedAtUtc = SYSDATETIMEOFFSET()")]
    public async Task ConsistentRefundState_IsAccepted(string set)
    {
        var sellerOrderId = await SellerOrderIdAsync();

        Assert.Equal(1, await UpdateAsync(sellerOrderId, set));
    }

    [Fact]
    public async Task SameRefundId_OnTwoSellerOrders_IsRejected()
    {
        var first = await SellerOrderIdAsync();
        var second = await SellerOrderIdAsync();
        var refundId = Guid.NewGuid();

        Assert.Equal(1, await UpdateAsync(first, $"Status = 'Rejected', RefundStatus = 'Pending', RefundId = '{refundId}'"));

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            UpdateAsync(second, $"Status = 'Rejected', RefundStatus = 'Pending', RefundId = '{refundId}'"));

        Assert.Equal(UniqueIndexViolation, exception.Number);
    }
}
