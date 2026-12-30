using ECommerce.FakePaymentProvider.Configuration;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Persistence;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ECommerce.IntegrationTests.FakePaymentProvider;

/// <summary>
/// A FakePaymentProvider database for tests. Every operation gets its own
/// <c>DbContext</c> and connection, like a request to the provider does.
/// </summary>
public sealed class FakeProviderDatabase(string connectionString)
{
    public string ConnectionString { get; } = connectionString;

    public FakePaymentProviderDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<FakePaymentProviderDbContext>()
            .UseSqlServer(ConnectionString)
            .Options);

    public async Task<T> UseStoreAsync<T>(
        TimeProvider clock,
        Func<PaymentSessionStore, Task<T>> action,
        decimal? declinedAmount = null)
    {
        await using var db = CreateDbContext();

        return await action(new PaymentSessionStore(
            db,
            clock,
            Options.Create(new FakeProviderOptions
            {
                Refunds = new RefundSimulationOptions { DeclinedAmount = declinedAmount }
            })));
    }

    public async Task<PaymentSession> SeedSessionAsync(
        DateTimeOffset now,
        decimal amount = 100m,
        string currency = "EUR",
        FakePaymentStatus status = FakePaymentStatus.Succeeded)
    {
        var session = new PaymentSession
        {
            PaymentId = Guid.NewGuid(),
            Amount = amount,
            Currency = currency,
            Status = status,
            CreatedAt = now,
            PaidAt = status == FakePaymentStatus.Succeeded ? now : null,
            ExpiresAtUtc = now.AddMinutes(30)
        };

        await using var db = CreateDbContext();
        db.PaymentSessions.Add(session);
        await db.SaveChangesAsync();

        return session;
    }

    public async Task<PaymentSession> ReadSessionAsync(string id)
    {
        await using var db = CreateDbContext();

        return await db.PaymentSessions.AsNoTracking().SingleAsync(session => session.Id == id);
    }

    public async Task<int> CountSessionsAsync(Guid paymentId)
    {
        await using var db = CreateDbContext();

        return await db.PaymentSessions.CountAsync(session => session.PaymentId == paymentId);
    }

    public async Task<List<ProviderRefund>> ReadRefundsAsync(string providerPaymentId)
    {
        await using var db = CreateDbContext();

        return await db.Refunds.AsNoTracking()
            .Where(refund => refund.ProviderPaymentId == providerPaymentId)
            .OrderBy(refund => refund.CreatedAt)
            .ToListAsync();
    }

    /// <summary>
    /// Reads the committed status and payment time while taking the session's
    /// update lock. Fails after 5 seconds if a transaction still holds it.
    /// </summary>
    public async Task<(FakePaymentStatus Status, DateTimeOffset? PaidAt)> ReadUnlockedSessionAsync(string id)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SET LOCK_TIMEOUT 5000; " +
            "SELECT [Status], [PaidAt] FROM [PaymentSessions] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = @id";
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());

        return (
            (FakePaymentStatus)reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetDateTimeOffset(1));
    }

    /// <summary>Holds the update lock of a session row until released or disposed.</summary>
    public async Task<SessionLock> LockSessionAsync(string id)
    {
        var connection = new SqlConnection(ConnectionString);

        try
        {
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "SELECT [Id] FROM [PaymentSessions] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = @id";
            command.Parameters.AddWithValue("@id", id);
            Assert.NotNull(await command.ExecuteScalarAsync());

            return new SessionLock(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public sealed class SessionLock(SqlConnection connection, SqlTransaction transaction) : IAsyncDisposable
    {
        public Task ReleaseAsync() => transaction.RollbackAsync();

        // Closing the connection rolls back a transaction that is still open.
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}

/// <summary>One migrated provider database, shared by the tests of a class.</summary>
public sealed class FakeProviderDatabaseFixture(SqlServerFixture sqlServer) : IAsyncLifetime
{
    public FakeProviderDatabase Database { get; } =
        new(sqlServer.CreateConnectionString("FakeProvider"));

    public async Task InitializeAsync()
    {
        await using var db = Database.CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;
}
