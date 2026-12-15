using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// The database itself rejects inconsistent financial states, whatever
/// code writes them. The schema comes from applying all migrations.
/// </summary>
public sealed class OrderPaymentConstraintTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const int CheckConstraintViolation = 547;

    [Theory]
    [InlineData("UPDATE Orders SET PaymentStatus = 'Paid' WHERE Id = {0}")]
    [InlineData("UPDATE Orders SET PaymentStatus = 'PaymentPending', PaymentAttemptId = NULL WHERE Id = {0}")]
    [InlineData("UPDATE Orders SET PaymentStatus = 'Unknown' WHERE Id = {0}")]
    [InlineData("UPDATE Orders SET PaymentId = NEWID(), PaidAtUtc = SYSDATETIMEOFFSET() WHERE Id = {0}")]
    public async Task InconsistentPaymentState_IsRejectedByTheDatabase(string sql)
    {
        var (_, orderId) = await Host.CreateOrderAsync();

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            Host.QueryAsync(db => db.Database.ExecuteSqlRawAsync(
                string.Format(sql, orderId))));

        Assert.Equal(CheckConstraintViolation, exception.Number);
    }

    [Fact]
    public async Task ConsistentPaidState_IsAccepted()
    {
        var (_, orderId) = await Host.CreateOrderAsync();

        var affected = await Host.QueryAsync(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE Orders SET PaymentStatus = 'Paid', PaymentId = NEWID(), " +
            "PaidAtUtc = SYSDATETIMEOFFSET() WHERE Id = {0}",
            orderId));

        Assert.Equal(1, affected);
    }
}
