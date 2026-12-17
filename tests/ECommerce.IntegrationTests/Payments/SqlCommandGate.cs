using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Test interceptor for SQL commands recognized by a query tag (SQL comment).
/// It records the SQL Server session id (SPID) of every tagged command, can
/// hold a command <em>after</em> it executed (its transaction stays open and
/// its locks stay held) until the test releases it, and can fail a command
/// before it executes. Attach it to the <c>DbContext</c> of each operation.
/// </summary>
public sealed class SqlCommandGate : DbCommandInterceptor
{
    /// <summary>
    /// Name given to the conditional refund update. EF Core does not emit
    /// query tags for <c>ExecuteUpdate</c>, so it is recognized by its SQL.
    /// </summary>
    public const string RefundUpdate = "Refund.Update";

    /// <summary>
    /// Name given to a <c>SaveChanges</c> batch that inserts an outbox
    /// message (alone or together with a refund), recognized by its SQL.
    /// </summary>
    public const string OutboxInsert = "Outbox.Insert";

    /// <summary>A <c>SaveChanges</c> batch that inserts an inbox message.</summary>
    public const string InboxInsert = "Inbox.Insert";

    /// <summary>A conditional update of seller orders (<c>ExecuteUpdate</c>).</summary>
    public const string SellerOrderUpdate = "SellerOrder.Update";

    private readonly ConcurrentQueue<Hold> _holds = new();
    private readonly ConcurrentQueue<(string Tag, Exception Exception)> _failures = new();

    /// <summary>Every tagged command: its tag, its session id and its SQL.</summary>
    public ConcurrentQueue<(string Tag, int SessionId, string Sql)> Commands { get; } = new();

    /// <summary>
    /// Holds the next <paramref name="count"/> commands with
    /// <paramref name="tag"/> after they executed, until released.
    /// </summary>
    public Hold HoldAfter(string tag, int count = 1)
    {
        var hold = new Hold(tag, count);
        _holds.Enqueue(hold);

        return hold;
    }

    /// <summary>The next command with <paramref name="tag"/> throws before it runs.</summary>
    public void FailNext(string tag, Exception exception) =>
        _failures.Enqueue((tag, exception));

    public int[] SessionsOf(string tag) =>
        Commands.Where(command => command.Tag == tag)
            .Select(command => command.SessionId)
            .ToArray();

    /// <summary>Waits until <paramref name="count"/> commands with the tag have started.</summary>
    public async Task<int[]> WaitForSessionsAsync(string tag, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (true)
        {
            var sessions = SessionsOf(tag);

            if (sessions.Length >= count)
                return sessions;

            await Task.Delay(20, timeout.Token);
        }
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Before(command);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        await AfterAsync(command);
        return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Before(command);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        await AfterAsync(command);
        return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Before(command);
        return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        object? result,
        CancellationToken cancellationToken = default)
    {
        await AfterAsync(command);
        return await base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }

    private static string? TagOf(DbCommand command)
    {
        var sql = command.CommandText;

        if (sql.StartsWith("UPDATE [r]", StringComparison.Ordinal) &&
            sql.Contains("FROM [Refunds] AS [r]", StringComparison.Ordinal))
        {
            return RefundUpdate;
        }

        if (sql.Contains("INSERT INTO [OutboxMessages]", StringComparison.Ordinal))
            return OutboxInsert;

        if (sql.Contains("INSERT INTO [InboxMessages]", StringComparison.Ordinal))
            return InboxInsert;

        if (sql.StartsWith("UPDATE [s]", StringComparison.Ordinal) &&
            sql.Contains("FROM [SellerOrders] AS [s]", StringComparison.Ordinal))
        {
            return SellerOrderUpdate;
        }

        foreach (var line in command.CommandText.Split('\n'))
        {
            var trimmed = line.Trim();

            if (!trimmed.StartsWith("-- ", StringComparison.Ordinal))
                break;

            var tag = trimmed[3..];

            if (tag.StartsWith("Refund.", StringComparison.Ordinal) ||
                tag.StartsWith("Order.", StringComparison.Ordinal))
            {
                return tag;
            }
        }

        return null;
    }

    private void Before(DbCommand command)
    {
        var tag = TagOf(command);

        if (tag is null)
            return;

        Commands.Enqueue((tag, ((SqlConnection)command.Connection!).ServerProcessId, command.CommandText));

        foreach (var failure in _failures)
        {
            if (failure.Tag == tag && _failures.TryDequeue(out var next))
                throw next.Exception;
        }
    }

    private async Task AfterAsync(DbCommand command)
    {
        var tag = TagOf(command);

        if (tag is null)
            return;

        foreach (var hold in _holds)
        {
            if (hold.Tag == tag && hold.TryCapture(((SqlConnection)command.Connection!).ServerProcessId))
            {
                await hold.Released;
                return;
            }
        }
    }

    public sealed class Hold(string tag, int count)
    {
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly ConcurrentQueue<int> _held = new();
        private int _remaining = count;

        public string Tag { get; } = tag;

        internal Task Released => _released.Task;

        /// <summary>Session ids of the held commands, in arrival order.</summary>
        public int[] HeldSessions => _held.ToArray();

        internal bool TryCapture(int sessionId)
        {
            if (Interlocked.Decrement(ref _remaining) < 0)
                return false;

            _held.Enqueue(sessionId);
            return true;
        }

        /// <summary>Waits until <paramref name="count"/> commands are held; returns their sessions.</summary>
        public async Task<int[]> WaitUntilHeldAsync(int count = 1)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            while (_held.Count < count)
                await Task.Delay(20, timeout.Token);

            return HeldSessions;
        }

        public void Release() => _released.TrySetResult();
    }
}
