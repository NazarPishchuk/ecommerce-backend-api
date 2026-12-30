using Microsoft.Data.SqlClient;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Reads SQL Server's own view of running requests
/// (<c>sys.dm_exec_requests</c>, needs VIEW SERVER STATE; the test container
/// connects as <c>sa</c>) to prove that two transactions really overlap: one
/// session waits for a lock that another session holds.
/// </summary>
public static class SqlLockWaits
{
    public sealed record RequestState(int SessionId, string? WaitType, int BlockingSessionId);

    /// <summary>
    /// Waits until session <paramref name="waitingSession"/> is blocked by
    /// <paramref name="blockingSession"/> with a lock wait whose type starts
    /// with <paramref name="waitTypePrefix"/> (e.g. <c>LCK_M_U</c>).
    /// Fails after 10 seconds with the last observed state.
    /// </summary>
    public static Task<RequestState> WaitUntilBlockedAsync(
        string connectionString,
        int waitingSession,
        int blockingSession,
        string waitTypePrefix = "LCK_M_U") =>
        WaitUntilBlockedByAnyAsync(connectionString, waitingSession, [blockingSession], waitTypePrefix);

    /// <summary>
    /// Like <see cref="WaitUntilBlockedAsync"/>, for a queue of waiters: SQL
    /// Server reports a queued waiter as blocked by the waiter ahead of it,
    /// so any of <paramref name="blockingSessions"/> is accepted.
    /// </summary>
    public static async Task<RequestState> WaitUntilBlockedByAnyAsync(
        string connectionString,
        int waitingSession,
        IReadOnlyCollection<int> blockingSessions,
        string waitTypePrefix = "LCK_M_U")
    {
        Assert.DoesNotContain(waitingSession, blockingSessions);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        RequestState? last = null;

        while (DateTime.UtcNow < deadline)
        {
            last = await ReadAsync(connectionString, waitingSession);

            if (last is { WaitType: not null } &&
                last.WaitType.StartsWith(waitTypePrefix, StringComparison.Ordinal) &&
                blockingSessions.Contains(last.BlockingSessionId))
            {
                return last;
            }

            await Task.Delay(25);
        }

        Assert.Fail(
            $"Session {waitingSession} was not blocked by session(s) {string.Join(", ", blockingSessions)} " +
            $"with {waitTypePrefix}*. Last state: {last?.ToString() ?? "no running request"}.");

        throw new InvalidOperationException("Unreachable.");
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> requests in the
    /// connection's database wait for a lock. Fails after 10 seconds.
    /// </summary>
    public static async Task WaitForWaitersAsync(string connectionString, int count)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.dm_exec_requests " +
            "WHERE database_id = DB_ID() AND wait_type LIKE 'LCK[_]M[_]%'";

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var waiting = 0;

        while (DateTime.UtcNow < deadline)
        {
            waiting = (int)(await command.ExecuteScalarAsync())!;

            if (waiting >= count)
                return;

            await Task.Delay(25);
        }

        Assert.Fail($"Only {waiting} of {count} requests are waiting for a lock.");
    }

    /// <summary>Whether the session has an open transaction now.</summary>
    public static async Task<bool> HasOpenTransactionAsync(string connectionString, int sessionId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.dm_tran_session_transactions WHERE session_id = @sessionId";
        command.Parameters.AddWithValue("@sessionId", sessionId);

        return (int)(await command.ExecuteScalarAsync())! > 0;
    }

    /// <summary>The running request of a session, or null if it runs nothing now.</summary>
    public static async Task<RequestState?> ReadAsync(string connectionString, int sessionId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT wait_type, blocking_session_id FROM sys.dm_exec_requests WHERE session_id = @sessionId";
        command.Parameters.AddWithValue("@sessionId", sessionId);

        await using var reader = await command.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
            return null;

        return new RequestState(
            sessionId,
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? 0 : reader.GetInt16(1));
    }
}
