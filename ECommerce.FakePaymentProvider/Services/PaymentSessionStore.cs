using System.Data;
using ECommerce.FakePaymentProvider.Configuration;
using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

/// <summary>
/// Sessions and refunds in SQL Server. Completing a session and refunding it
/// both take an update lock on the session row in a short transaction, so
/// they are serialized per session across all provider instances. Unique
/// keys guarantee one session per payment id and one decision per refund id.
/// </summary>
public class PaymentSessionStore(
    FakePaymentProviderDbContext dbContext,
    TimeProvider timeProvider,
    IOptions<FakeProviderOptions> options) : IPaymentSessionStore
{
    private const int SqlPrimaryKeyViolation = 2627;
    private const int SqlUniqueIndexViolation = 2601;

    public async Task<SessionCreation> GetOrCreateAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        string? returnUrl,
        CancellationToken cancellationToken)
    {
        var existing = await FindByPaymentIdAsync(paymentId, cancellationToken);

        if (existing is not null)
            return ToExisting(existing, amount, currency, expiresAtUtc);

        var now = timeProvider.GetUtcNow();

        if (now >= expiresAtUtc)
            return new SessionCreation(SessionCreationStatus.Expired, null);

        var session = new PaymentSession
        {
            PaymentId = paymentId,
            Amount = amount,
            Currency = currency,
            ExpiresAtUtc = expiresAtUtc.ToUniversalTime(),
            ReturnUrl = returnUrl,
            CreatedAt = now
        };

        dbContext.PaymentSessions.Add(session);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            IsViolationOf(
                exception,
                SqlUniqueIndexViolation,
                PaymentSessionConfiguration.PaymentIdIndexName))
        {
            // A concurrent request created the session of this payment id.
            dbContext.ChangeTracker.Clear();

            existing = await FindByPaymentIdAsync(paymentId, cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Payment '{paymentId}' caused a duplicate key but has no session.");

            return ToExisting(existing, amount, currency, expiresAtUtc);
        }

        dbContext.ChangeTracker.Clear();

        return new SessionCreation(SessionCreationStatus.Created, session);
    }

    public async Task<PaymentSession?> GetByIdAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var session = await dbContext.PaymentSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(session => session.Id == id, cancellationToken);

        return WithExactId(session, id);
    }

    public async Task<SessionCompletion> CompleteAsync(
        string id,
        bool succeeded,
        CancellationToken cancellationToken)
    {
        var targetStatus = succeeded
            ? FakePaymentStatus.Succeeded
            : FakePaymentStatus.Failed;

        SessionCompletionResult result;

        await using (var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken))
        {
            var session = await LockSessionAsync(id, cancellationToken);

            if (session is null)
                return new SessionCompletion(SessionCompletionResult.NotFound, null);

            if (session.Status != FakePaymentStatus.Pending)
            {
                return session.Status == targetStatus
                    ? new SessionCompletion(SessionCompletionResult.AlreadyCompleted, session)
                    : new SessionCompletion(SessionCompletionResult.Conflict, null);
            }

            // Read only now that the lock is held: the deadline may have
            // passed while this request waited for the database.
            var now = timeProvider.GetUtcNow();
            result = SessionCompletionResult.Completed;

            if (succeeded && now >= session.ExpiresAtUtc)
            {
                targetStatus = FakePaymentStatus.Failed;
                result = SessionCompletionResult.Expired;
            }

            DateTimeOffset? paidAt =
                targetStatus == FakePaymentStatus.Succeeded ? now : null;

            var affectedRows = await dbContext.PaymentSessions
                .Where(session =>
                    session.Id == id &&
                    session.Status == FakePaymentStatus.Pending)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(session => session.Status, targetStatus)
                        .SetProperty(session => session.PaidAt, paidAt),
                    cancellationToken);

            if (affectedRows != 1)
            {
                throw new InvalidOperationException(
                    $"Payment session '{id}' changed while it was locked.");
            }

            await transaction.CommitAsync(cancellationToken);
        }

        // ExecuteUpdate bypasses loaded entities, so the committed row is
        // read again. It is terminal and can no longer change.
        var completed = await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Payment session '{id}' disappeared after it was completed.");

        return new SessionCompletion(result, completed);
    }

    /// <summary>
    /// Decides a refund synchronously and stores it, or returns the stored
    /// refund with the same id. The decision is made under the session's row
    /// lock, so concurrent refunds of one session cannot together exceed its
    /// amount.
    /// </summary>
    public async Task<RefundRequestOutcome> RequestRefundAsync(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        // A stored refund never changes, so it is returned without a lock.
        var existing = await FindRefundAsync(refundId, cancellationToken);

        if (existing is not null)
            return ToExisting(existing, providerPaymentId, amount, currency);

        await using (var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken))
        {
            var session = await LockSessionAsync(providerPaymentId, cancellationToken);

            // A concurrent request with the same id may have committed while
            // this one waited for the lock.
            existing = await FindRefundAsync(refundId, cancellationToken);

            if (existing is not null)
                return ToExisting(existing, providerPaymentId, amount, currency);

            if (session is null)
            {
                return new RefundRequestOutcome(
                    RefundRequestStatus.PaymentNotFound,
                    null);
            }

            var failureCode = await DecideFailureAsync(
                session,
                amount,
                currency,
                cancellationToken);

            dbContext.Refunds.Add(new ProviderRefund
            {
                RefundId = refundId,
                ProviderPaymentId = session.Id,
                Amount = amount,
                Currency = currency,
                Status = failureCode is null
                    ? ProviderRefundStatus.Succeeded
                    : ProviderRefundStatus.Failed,
                FailureCode = failureCode,
                CreatedAt = timeProvider.GetUtcNow()
            });

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (
                IsViolationOf(
                    exception,
                    SqlPrimaryKeyViolation,
                    ProviderRefundConfiguration.PrimaryKeyName))
            {
                // The same refund id was committed concurrently for another
                // session (requests for this session wait for its lock).
                await transaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();

                existing = await FindRefundAsync(refundId, cancellationToken)
                    ?? throw new InvalidOperationException(
                        $"Refund '{refundId}' caused a duplicate key but does not exist.");

                return ToExisting(existing, providerPaymentId, amount, currency);
            }
        }

        dbContext.ChangeTracker.Clear();

        // Answer with the stored row, exactly as repeated requests will.
        var stored = await FindRefundAsync(refundId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Refund '{refundId}' disappeared after it was stored.");

        return new RefundRequestOutcome(RefundRequestStatus.Created, stored);
    }

    private async Task<string?> DecideFailureAsync(
        PaymentSession session,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (session.Status != FakePaymentStatus.Succeeded)
            return RefundFailureCodes.PaymentNotSucceeded;

        if (currency != session.Currency)
            return RefundFailureCodes.CurrencyMismatch;

        var refunded = await dbContext.Refunds
            .Where(refund =>
                refund.ProviderPaymentId == session.Id &&
                refund.Status == ProviderRefundStatus.Succeeded)
            .SumAsync(refund => refund.Amount, cancellationToken);

        if (refunded + amount > session.Amount)
            return RefundFailureCodes.ExceedsRefundableAmount;

        if (options.Value.Refunds.DeclinedAmount == amount)
            return RefundFailureCodes.Declined;

        return null;
    }

    /// <summary>
    /// Reads the session with an update lock held until the current
    /// transaction ends.
    /// </summary>
    private async Task<PaymentSession?> LockSessionAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var sessions = await dbContext.PaymentSessions
            .FromSql($"SELECT * FROM [PaymentSessions] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}")
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return WithExactId(sessions.SingleOrDefault(), id);
    }

    private Task<PaymentSession?> FindByPaymentIdAsync(
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        return dbContext.PaymentSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(
                session => session.PaymentId == paymentId,
                cancellationToken);
    }

    private Task<ProviderRefund?> FindRefundAsync(
        Guid refundId,
        CancellationToken cancellationToken)
    {
        return dbContext.Refunds
            .AsNoTracking()
            .SingleOrDefaultAsync(
                refund => refund.RefundId == refundId,
                cancellationToken);
    }

    /// <summary>
    /// SQL Server's default collation ignores case and trailing spaces;
    /// session ids must match exactly.
    /// </summary>
    private static PaymentSession? WithExactId(PaymentSession? session, string id) =>
        string.Equals(session?.Id, id, StringComparison.Ordinal) ? session : null;

    private static SessionCreation ToExisting(
        PaymentSession existing,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc)
    {
        if (existing.Amount != amount ||
            existing.Currency != currency ||
            existing.ExpiresAtUtc != expiresAtUtc)
        {
            return new SessionCreation(
                SessionCreationStatus.ParametersMismatch,
                null);
        }

        return new SessionCreation(SessionCreationStatus.Existing, existing);
    }

    private static RefundRequestOutcome ToExisting(
        ProviderRefund existing,
        string providerPaymentId,
        decimal amount,
        string currency)
    {
        if (existing.ProviderPaymentId != providerPaymentId ||
            existing.Amount != amount ||
            existing.Currency != currency)
        {
            return new RefundRequestOutcome(
                RefundRequestStatus.ParametersMismatch,
                null);
        }

        return new RefundRequestOutcome(RefundRequestStatus.Existing, existing);
    }

    /// <summary>
    /// Whether the save failed on exactly this unique key. The error message
    /// names the violated key; any other database error is not handled.
    /// </summary>
    private static bool IsViolationOf(
        DbUpdateException exception,
        int errorNumber,
        string keyName)
    {
        return exception.InnerException is SqlException sqlException &&
            sqlException.Number == errorNumber &&
            sqlException.Message.Contains($"'{keyName}'", StringComparison.Ordinal);
    }
}
