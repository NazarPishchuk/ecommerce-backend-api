using System.Data;
using ECommerce.Contracts.Payments;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.PaymentService.Services;

/// <summary>
/// Full and partial refunds of succeeded payments.
/// <para>
/// A refund is reserved first: in a short transaction that holds an update
/// lock on the payment row, the pending and succeeded refunds of the payment
/// are summed and the new refund is inserted as <see cref="RefundStatus.Pending"/>.
/// The transaction is committed before the provider is called, and no
/// transaction or lock is held during the call. A final outcome is stored
/// by a conditional update under the same payment lock, so every change to
/// the refunds of one payment is serialized (lock order: payment, then
/// refund) and the sum can never exceed the paid amount.
/// </para>
/// <para>
/// Only an authoritative provider answer completes a refund. A timeout, a
/// transport error or an answer that cannot be trusted keeps it pending with
/// the amount reserved; repeating the request with the same refund id asks
/// the provider again, which is idempotent by refund id.
/// </para>
/// <para>
/// Every first terminal status (a pending refund completed by the provider's
/// answer, or a request refused because it exceeds the refundable amount)
/// adds its <c>RefundSucceeded</c>/<c>RefundFailed</c> outbox message in the
/// same transaction, so exactly one outcome event exists per refund id.
/// </para>
/// </summary>
public sealed class RefundService(
    PaymentDbContext dbContext,
    IPaymentProvider paymentProvider,
    TimeProvider timeProvider,
    ILogger<RefundService> logger) : IRefundService
{
    private const int SqlPrimaryKeyViolation = 2627;

    public async Task<RefundRequestResult> RequestRefundAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        var normalizedCurrency = currency.ToUpperInvariant();

        var existing = await FindRefundAsync(refundId, cancellationToken);

        if (existing is not null)
        {
            return await ResumeAsync(
                existing,
                paymentId,
                amount,
                normalizedCurrency,
                cancellationToken);
        }

        var reservation = await ReserveAsync(
            paymentId,
            refundId,
            amount,
            normalizedCurrency,
            cancellationToken);

        if (reservation.Existing is not null)
        {
            return await ResumeAsync(
                reservation.Existing,
                paymentId,
                amount,
                normalizedCurrency,
                cancellationToken);
        }

        if (reservation.Decided is not null)
        {
            return new RefundRequestResult(
                RefundRequestStatus.Created,
                RefundDto.From(reservation.Decided));
        }

        if (reservation.Refund is null)
            return new RefundRequestResult(reservation.Status, null);

        var refund = await ExecuteAsync(
            reservation.Refund,
            reservation.ProviderPaymentId!,
            cancellationToken);

        return new RefundRequestResult(RefundRequestStatus.Created, refund);
    }

    public async Task<RefundDto?> GetRefundAsync(
        Guid paymentId,
        Guid refundId,
        CancellationToken cancellationToken = default)
    {
        var refund = await dbContext.Refunds
            .AsNoTracking()
            .SingleOrDefaultAsync(
                refund => refund.Id == refundId && refund.PaymentId == paymentId,
                cancellationToken);

        return refund is null ? null : RefundDto.From(refund);
    }

    /// <summary>
    /// Stores the provider's final outcome of a pending refund. Under the
    /// payment lock, only a pending refund is changed; if it is already
    /// final, the stored outcome is kept and returned.
    /// </summary>
    public async Task<RefundDto> CompleteAsync(
        Guid refundId,
        PaymentProviderRefundResult result,
        CancellationToken cancellationToken = default)
    {
        var (status, providerRefundId, failureCode) = result switch
        {
            PaymentProviderRefundResult.Succeeded succeeded =>
                (RefundStatus.Succeeded, succeeded.ProviderRefundId, (string?)null),

            PaymentProviderRefundResult.Failed failed =>
                (RefundStatus.Failed, failed.ProviderRefundId, failed.FailureCode),

            _ => throw new InvalidOperationException(
                "Unknown provider refund result.")
        };

        var paymentId = await dbContext.Refunds
            .AsNoTracking()
            .Where(refund => refund.Id == refundId)
            .Select(refund => (Guid?)refund.PaymentId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                $"Refund '{refundId}' does not exist.");

        var completedAtUtc = timeProvider.GetUtcNow();
        int affectedRows;

        await using (var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken))
        {
            var payment = await LockPaymentAsync(
                paymentId,
                RefundQueryTags.LockPaymentForCompletion,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Payment '{paymentId}' of refund '{refundId}' does not exist.");

            affectedRows = await dbContext.Refunds
                .Where(refund =>
                    refund.Id == refundId &&
                    refund.Status == RefundStatus.Pending)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(refund => refund.Status, status)
                        .SetProperty(refund => refund.CompletedAtUtc, completedAtUtc)
                        .SetProperty(refund => refund.ProviderRefundId, providerRefundId)
                        .SetProperty(refund => refund.FailureCode, failureCode),
                    cancellationToken);

            if (affectedRows == 1)
            {
                // This call made the refund final: announce it atomically.
                var completed = await FindRefundAsync(refundId, cancellationToken)
                    ?? throw new InvalidOperationException(
                        $"Refund '{refundId}' disappeared while it was completed.");

                dbContext.OutboxMessages.Add(RefundOutcomeMessages.Create(
                    completed,
                    payment.OrderId,
                    completedAtUtc));

                await dbContext.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();
        }

        var stored = await FindRefundAsync(refundId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Refund '{refundId}' disappeared while it was completed.");

        if (affectedRows == 0 &&
            (stored.Status != status ||
             stored.ProviderRefundId != providerRefundId ||
             stored.FailureCode != failureCode))
        {
            logger.LogError(
                "Refund {RefundId} is already {StoredStatus} ({StoredFailureCode}); " +
                "the provider now reports {ReportedStatus} ({ReportedFailureCode}). " +
                "The stored outcome is kept.",
                refundId,
                stored.Status,
                stored.FailureCode,
                status,
                failureCode);
        }

        return RefundDto.From(stored);
    }

    /// <summary>
    /// Continues a refund that already exists: the request must repeat its
    /// parameters exactly. A final refund is returned as stored; a pending
    /// one is sent to the provider again.
    /// </summary>
    private async Task<RefundRequestResult> ResumeAsync(
        Refund existing,
        Guid paymentId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (existing.PaymentId != paymentId ||
            existing.Amount != amount ||
            !string.Equals(existing.Currency, currency, StringComparison.Ordinal))
        {
            return new RefundRequestResult(
                RefundRequestStatus.ParametersMismatch,
                null);
        }

        if (existing.Status != RefundStatus.Pending)
        {
            return new RefundRequestResult(
                RefundRequestStatus.Existing,
                RefundDto.From(existing));
        }

        // A refund is reserved only for a succeeded payment, and a succeeded
        // payment always has its provider payment id; neither changes later.
        var providerPaymentId = await dbContext.Payments
            .AsNoTracking()
            .Where(payment => payment.Id == existing.PaymentId)
            .Select(payment => payment.ProviderPaymentId)
            .SingleAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                $"Payment '{existing.PaymentId}' of refund '{existing.Id}' has no provider payment id.");

        var refund = await ExecuteAsync(
            existing,
            providerPaymentId,
            cancellationToken);

        return new RefundRequestResult(RefundRequestStatus.Existing, refund);
    }

    /// <summary>
    /// Reserves the refund in one short transaction under the payment's
    /// update lock and commits it as pending.
    /// </summary>
    private async Task<Reservation> ReserveAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        var payment = await LockPaymentAsync(
            paymentId,
            RefundQueryTags.LockPaymentForReservation,
            cancellationToken);

        if (payment is null)
            return Reservation.Rejected(RefundRequestStatus.PaymentNotFound);

        // A concurrent request with the same id may have committed while
        // this one waited for the lock.
        var existing = await FindRefundAsync(refundId, cancellationToken);

        if (existing is not null)
            return Reservation.Found(existing);

        if (payment.Status != PaymentStatus.Succeeded)
            return Reservation.Rejected(RefundRequestStatus.PaymentNotRefundable);

        if (payment.ProviderPaymentId is null)
        {
            throw new InvalidOperationException(
                $"Succeeded payment '{paymentId}' has no provider payment id.");
        }

        if (!string.Equals(payment.Currency, currency, StringComparison.Ordinal))
            return Reservation.Rejected(RefundRequestStatus.CurrencyMismatch);

        var reserved = await dbContext.Refunds
            .AsNoTracking()
            .TagWith(RefundQueryTags.SumReserved)
            .Where(refund =>
                refund.PaymentId == paymentId &&
                (refund.Status == RefundStatus.Pending ||
                 refund.Status == RefundStatus.Succeeded))
            .SumAsync(refund => (decimal?)refund.Amount, cancellationToken)
            ?? 0m;

        var now = timeProvider.GetUtcNow();

        if (reserved + amount > payment.Amount)
        {
            // A definitive business refusal: stored as a final Failed refund
            // with its outcome event, so the refund id can never be decided
            // differently later. A Failed refund does not reserve anything.
            var refused = new Refund
            {
                Id = refundId,
                PaymentId = paymentId,
                Amount = amount,
                Currency = currency,
                Status = RefundStatus.Failed,
                CreatedAtUtc = now,
                CompletedAtUtc = now,
                FailureCode = RefundRejectionCodes.ExceedsRefundableAmount
            };

            dbContext.Refunds.Add(refused);
            dbContext.OutboxMessages.Add(RefundOutcomeMessages.Create(
                refused,
                payment.OrderId,
                now));

            var refusedConflict = await TrySaveNewRefundAsync(
                transaction,
                refundId,
                cancellationToken);

            if (refusedConflict is not null)
                return refusedConflict;

            logger.LogError(
                "Refund {RefundId} of {Amount} {Currency} for payment {PaymentId} exceeds the refundable amount " +
                "({ReservedAmount} of {PaidAmount} already pending or refunded). Stored as failed.",
                refundId,
                amount,
                currency,
                paymentId,
                reserved,
                payment.Amount);

            return Reservation.Refused(refused);
        }

        var refund = new Refund
        {
            Id = refundId,
            PaymentId = paymentId,
            Amount = amount,
            Currency = currency,
            Status = RefundStatus.Pending,
            CreatedAtUtc = now
        };

        dbContext.Refunds.Add(refund);

        var conflict = await TrySaveNewRefundAsync(
            transaction,
            refundId,
            cancellationToken);

        if (conflict is not null)
            return conflict;

        return Reservation.Reserved(refund, payment.ProviderPaymentId);
    }

    /// <summary>
    /// Saves and commits a newly added refund (and any outbox message added
    /// with it). If the same refund id was committed concurrently for another
    /// payment (requests for this payment wait for its lock), the transaction
    /// is rolled back and the existing refund is returned instead.
    /// </summary>
    private async Task<Reservation?> TrySaveNewRefundAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        Guid refundId,
        CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is SqlException { Number: SqlPrimaryKeyViolation })
        {
            // The same refund id was committed concurrently for another
            // payment (requests for this payment wait for its lock).
            await transaction.RollbackAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();

            return Reservation.Found(
                await FindRefundAsync(refundId, cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Refund '{refundId}' caused a duplicate key but does not exist."));
        }

        await transaction.CommitAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();

        return null;
    }

    /// <summary>
    /// Asks the provider to refund a pending refund, outside any transaction,
    /// and stores an authoritative answer. Any other outcome keeps the refund
    /// pending. Only the caller's own cancellation is rethrown; a provider
    /// timeout is an unclear outcome like any transport failure.
    /// </summary>
    private async Task<RefundDto> ExecuteAsync(
        Refund refund,
        string providerPaymentId,
        CancellationToken cancellationToken)
    {
        PaymentProviderRefundResult result;

        try
        {
            result = await paymentProvider.RefundAsync(
                providerPaymentId,
                refund.Id,
                refund.Amount,
                refund.Currency,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PaymentProviderProtocolException exception)
        {
            logger.LogError(
                exception,
                "Refund {RefundId} of payment {PaymentId} stays pending: the provider answer cannot be trusted.",
                refund.Id,
                refund.PaymentId);

            return await ReadAsync(refund, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Refund {RefundId} of payment {PaymentId} stays pending: the provider outcome is unknown.",
                refund.Id,
                refund.PaymentId);

            return await ReadAsync(refund, cancellationToken);
        }

        // The provider has decided: store it even if the caller gives up now.
        return await CompleteAsync(refund.Id, result, CancellationToken.None);
    }

    private async Task<RefundDto> ReadAsync(
        Refund refund,
        CancellationToken cancellationToken)
    {
        var stored = await FindRefundAsync(refund.Id, cancellationToken);

        return RefundDto.From(stored ?? refund);
    }

    /// <summary>
    /// Reads the payment with an update lock held until the current
    /// transaction ends. <c>FromSql</c> on the entity set must return every
    /// mapped column, hence <c>SELECT *</c>; the SQL is not composed
    /// (<see cref="EntityFrameworkQueryableExtensions.ToListAsync{TSource}"/>,
    /// then a single row in memory), so it runs exactly as written with
    /// <paramref name="paymentId"/> as a parameter.
    /// </summary>
    private async Task<Payment?> LockPaymentAsync(
        Guid paymentId,
        string tag,
        CancellationToken cancellationToken)
    {
        var payments = await dbContext.Payments
            .FromSql($"SELECT * FROM [Payments] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {paymentId}")
            .AsNoTracking()
            .TagWith(tag)
            .ToListAsync(cancellationToken);

        return payments.SingleOrDefault();
    }

    private Task<Refund?> FindRefundAsync(
        Guid refundId,
        CancellationToken cancellationToken)
    {
        return dbContext.Refunds
            .AsNoTracking()
            .SingleOrDefaultAsync(
                refund => refund.Id == refundId,
                cancellationToken);
    }

    private sealed record Reservation(
        RefundRequestStatus Status,
        Refund? Refund,
        Refund? Existing,
        string? ProviderPaymentId,
        Refund? Decided = null)
    {
        public static Reservation Reserved(Refund refund, string providerPaymentId) =>
            new(RefundRequestStatus.Created, refund, null, providerPaymentId);

        public static Reservation Found(Refund existing) =>
            new(RefundRequestStatus.Existing, null, existing, null);

        /// <summary>Stored as final (Failed) without calling the provider.</summary>
        public static Reservation Refused(Refund failed) =>
            new(RefundRequestStatus.Created, null, null, null, failed);

        public static Reservation Rejected(RefundRequestStatus status) =>
            new(status, null, null, null);
    }
}
