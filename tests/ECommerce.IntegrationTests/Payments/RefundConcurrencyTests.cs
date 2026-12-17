using ECommerce.Contracts.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using ECommerce.PaymentService.Services;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// Concurrent refund operations, each on its own <c>DbContext</c> and
/// connection. Overlap is not assumed from parallel tasks: one operation is
/// held inside its open transaction right after it locked the payment, and
/// SQL Server's <c>sys.dm_exec_requests</c> must show the other session
/// waiting for that lock (<c>LCK_M_U</c>, blocked by the first session)
/// before the first one is released. The final database state is asserted.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundConcurrencyTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly RefundTestDatabase _db = new(sqlServer.CreateConnectionString(nameof(RefundConcurrencyTests)));
    private readonly FakeProvider _provider = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private SqlCommandGate Gate => _db.Gate;

    public Task InitializeAsync() => _db.MigrateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<RefundRequestResult> RefundAsync(Guid paymentId, Guid refundId, decimal amount) =>
        Task.Run(() => _db.UseServiceAsync(_provider, _clock, service =>
            service.RequestRefundAsync(paymentId, refundId, amount, "EUR")));

    private Task<RefundDto> CompleteAsync(Guid refundId, PaymentProviderRefundResult result) =>
        Task.Run(() => _db.UseServiceAsync(_provider, _clock, service =>
            service.CompleteAsync(refundId, result)));

    /// <summary>A pending refund: the provider call fails once, the reservation stays.</summary>
    private async Task<Guid> CreatePendingRefundAsync(Guid paymentId, decimal amount)
    {
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new HttpRequestException("Unavailable."));

        var result = await RefundAsync(paymentId, refundId, amount);
        Assert.Equal(RefundStatus.Pending, result.Refund!.Status);

        return refundId;
    }

    /// <summary>Waits for a session that starts a command with the tag after <paramref name="seenBefore"/> ones.</summary>
    private async Task<int> WaitForNextSessionAsync(string tag, int seenBefore)
    {
        var sessions = await Gate.WaitForSessionsAsync(tag, seenBefore + 1);

        return sessions[seenBefore];
    }

    [Fact]
    public async Task Reservations_OfOnePayment_WaitForThePaymentLock_AndCannotOverspend()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForReservation);
        var seen = Gate.SessionsOf(RefundQueryTags.LockPaymentForReservation).Length;

        var first = RefundAsync(payment.Id, Guid.NewGuid(), 70m);
        var second = Task.FromResult<RefundRequestResult>(null!);

        try
        {
            var firstSession = (await hold.WaitUntilHeldAsync())[0];
            Assert.True(await SqlLockWaits.HasOpenTransactionAsync(_db.ConnectionString, firstSession));

            second = RefundAsync(payment.Id, Guid.NewGuid(), 50m);
            var secondSession = await WaitForNextSessionAsync(RefundQueryTags.LockPaymentForReservation, seen + 1);

            await SqlLockWaits.WaitUntilBlockedAsync(_db.ConnectionString, secondSession, firstSession, "LCK_M_U");
            Assert.False(second.IsCompleted);
        }
        finally
        {
            hold.Release();
        }

        var (firstResult, secondResult) = (await first, await second);

        Assert.Equal(RefundRequestStatus.Created, firstResult.Status);
        Assert.Equal(RefundStatus.Succeeded, firstResult.Refund!.Status);
        RefundAssert.RefusedAsExceeding(secondResult, 50m);

        // The refused request is stored as Failed and does not reserve anything.
        var refunds = await _db.ReadRefundsAsync(payment.Id);
        Assert.Equal(2, refunds.Count);
        Assert.Single(refunds, refund => refund.Status == RefundStatus.Succeeded && refund.Amount == 70m);
        Assert.Equal(70m, await _db.ReservedAsync(payment.Id));
        Assert.Equal(1, _provider.FinancialEffects);

        await RefundAssert.SingleSucceededEventAsync(_db, firstResult.Refund.RefundId);
        await RefundAssert.SingleFailedEventAsync(
            _db, secondResult.Refund!.RefundId, RefundRejectionCodes.ExceedsRefundableAmount);
    }

    [Fact]
    public async Task Reservations_OfDifferentPayments_DoNotWaitForEachOther()
    {
        var held = await _db.SeedPaymentAsync(amount: 100m);
        var other = await _db.SeedPaymentAsync(amount: 100m);
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForReservation);

        var first = RefundAsync(held.Id, Guid.NewGuid(), 70m);

        try
        {
            var firstSession = (await hold.WaitUntilHeldAsync())[0];

            // Completes while the first transaction still holds its payment lock.
            var otherResult = await RefundAsync(other.Id, Guid.NewGuid(), 50m).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(RefundRequestStatus.Created, otherResult.Status);
            Assert.Equal(RefundStatus.Succeeded, otherResult.Refund!.Status);
            Assert.False(first.IsCompleted);
            Assert.True(await SqlLockWaits.HasOpenTransactionAsync(_db.ConnectionString, firstSession));
        }
        finally
        {
            hold.Release();
        }

        Assert.Equal(RefundRequestStatus.Created, (await first).Status);
        Assert.Equal(70m, await _db.ReservedAsync(held.Id));
        Assert.Equal(50m, await _db.ReservedAsync(other.Id));
    }

    [Fact]
    public async Task SameRefundId_RequestedConcurrently_IsOneRefundWithOneFinancialEffect()
    {
        const int Requests = 5;
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        var refundId = Guid.NewGuid();
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForReservation);
        var seen = Gate.SessionsOf(RefundQueryTags.LockPaymentForReservation).Length;

        var first = RefundAsync(payment.Id, refundId, 60m);
        var others = Array.Empty<Task<RefundRequestResult>>();

        try
        {
            var firstSession = (await hold.WaitUntilHeldAsync())[0];

            others = Enumerable.Range(0, Requests - 1)
                .Select(_ => RefundAsync(payment.Id, refundId, 60m))
                .ToArray();

            var sessions = await Gate.WaitForSessionsAsync(RefundQueryTags.LockPaymentForReservation, seen + Requests);
            var waiting = sessions.Skip(seen + 1).ToArray();

            Assert.Equal(Requests - 1, waiting.Distinct().Count());
            Assert.DoesNotContain(firstSession, waiting);

            // Every waiter queues for the payment lock held by the first
            // transaction: directly, or behind another waiter of the queue.
            var participants = waiting.Append(firstSession).ToArray();
            var states = new List<SqlLockWaits.RequestState>();

            foreach (var session in waiting)
            {
                states.Add(await SqlLockWaits.WaitUntilBlockedByAnyAsync(
                    _db.ConnectionString,
                    session,
                    participants.Where(participant => participant != session).ToArray(),
                    "LCK_M_U"));
            }

            Assert.Contains(states, state => state.BlockingSessionId == firstSession);
        }
        finally
        {
            hold.Release();
        }

        var results = await Task.WhenAll(others.Prepend(first));

        // Responses may show different lifecycle states; the stored outcome is one.
        Assert.Single(results, result => result.Status == RefundRequestStatus.Created);
        Assert.All(results, result =>
        {
            Assert.Equal(refundId, result.Refund!.RefundId);
            Assert.Contains(result.Refund.Status, new[] { RefundStatus.Pending, RefundStatus.Succeeded });
        });

        var refund = Assert.Single(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(RefundStatus.Succeeded, refund.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Equal(60m, _provider.RefundedAmount);
    }

    [Fact]
    public async Task SameRefundId_ForTwoPayments_InOverlappingTransactions_IsStoredOnce()
    {
        var firstPayment = await _db.SeedPaymentAsync();
        var secondPayment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForReservation, count: 2);

        var first = RefundAsync(firstPayment.Id, refundId, 10m);
        var second = RefundAsync(secondPayment.Id, refundId, 10m);

        try
        {
            // Both transactions are open at the same time, each holding its own payment.
            var sessions = await hold.WaitUntilHeldAsync(2);

            Assert.NotEqual(sessions[0], sessions[1]);
            Assert.True(await SqlLockWaits.HasOpenTransactionAsync(_db.ConnectionString, sessions[0]));
            Assert.True(await SqlLockWaits.HasOpenTransactionAsync(_db.ConnectionString, sessions[1]));
        }
        finally
        {
            hold.Release();
        }

        var results = await Task.WhenAll(first, second);

        Assert.Single(results, result => result.Status == RefundRequestStatus.Created);
        Assert.Single(results, result => result.Status == RefundRequestStatus.ParametersMismatch);

        var stored = await _db.ReadRefundAsync(refundId);
        Assert.NotNull(stored);
        Assert.Equal(
            results.Single(result => result.Status == RefundRequestStatus.Created).Refund!.PaymentId,
            stored.PaymentId);
        Assert.Equal(1, _provider.FinancialEffects);
    }

    [Fact]
    public async Task ManyConcurrentRefunds_NeverExceedThePaidAmount()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        using var start = new ManualResetEventSlim();

        var requests = Enumerable.Range(0, 11)
            .Select(_ => Task.Run(async () =>
            {
                start.Wait();
                return await _db.UseServiceAsync(_provider, _clock, service =>
                    service.RequestRefundAsync(payment.Id, Guid.NewGuid(), 10m, "EUR"));
            }))
            .ToArray();

        start.Set();
        var results = await Task.WhenAll(requests);

        Assert.All(results, result => Assert.Equal(RefundRequestStatus.Created, result.Status));
        Assert.Equal(10, results.Count(result => result.Refund!.Status == RefundStatus.Succeeded));
        var refused = Assert.Single(results, result => result.Refund!.Status == RefundStatus.Failed);
        RefundAssert.RefusedAsExceeding(refused, 10m);
        Assert.Equal(100m, await _db.ReservedAsync(payment.Id));

        // One outcome event per refund, whichever way it became final.
        foreach (var result in results)
            Assert.Single(await _db.ReadOutcomeEventsAsync(result.Refund!.RefundId));

        Assert.Equal(10, _provider.FinancialEffects);
        Assert.Equal(100m, _provider.RefundedAmount);
    }

    [Fact]
    public async Task ConcurrentCompletions_OfOnePendingRefund_MakeOneTransition()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = await CreatePendingRefundAsync(payment.Id, 40m);
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForCompletion);
        var seen = Gate.SessionsOf(RefundQueryTags.LockPaymentForCompletion).Length;

        var first = CompleteAsync(refundId, new PaymentProviderRefundResult.Succeeded("fake_re_first"));
        var second = Task.FromResult<RefundDto>(null!);

        try
        {
            // The first completion holds its explicit transaction open with the payment locked.
            var firstSession = (await hold.WaitUntilHeldAsync())[0];
            Assert.True(await SqlLockWaits.HasOpenTransactionAsync(_db.ConnectionString, firstSession));

            second = CompleteAsync(refundId, new PaymentProviderRefundResult.Failed("Refund.Declined", null));
            var secondSession = await WaitForNextSessionAsync(RefundQueryTags.LockPaymentForCompletion, seen + 1);

            await SqlLockWaits.WaitUntilBlockedAsync(_db.ConnectionString, secondSession, firstSession, "LCK_M_U");
        }
        finally
        {
            hold.Release();
        }

        var (firstResult, secondResult) = (await first, await second);

        Assert.Equal(RefundStatus.Succeeded, firstResult.Status);
        Assert.Equal(firstResult, secondResult);

        var stored = await _db.ReadRefundAsync(refundId);
        Assert.Equal(RefundStatus.Succeeded, stored!.Status);
        Assert.Equal("fake_re_first", stored.ProviderRefundId);
        Assert.Null(stored.FailureCode);
    }

    [Fact]
    public async Task CompletionHoldingThePaymentLock_DelaysAReservation_WhichThenSeesTheReleasedAmount()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        var pendingId = await CreatePendingRefundAsync(payment.Id, 60m);
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForCompletion);
        var seen = Gate.SessionsOf(RefundQueryTags.LockPaymentForReservation).Length;

        var completion = CompleteAsync(pendingId, new PaymentProviderRefundResult.Failed("Refund.Declined", null));
        var reservation = Task.FromResult<RefundRequestResult>(null!);

        try
        {
            var completionSession = (await hold.WaitUntilHeldAsync())[0];

            reservation = RefundAsync(payment.Id, Guid.NewGuid(), 50m);
            var reservationSession = await WaitForNextSessionAsync(RefundQueryTags.LockPaymentForReservation, seen);

            // The reservation cannot sum the refunds while the completion changes one.
            await SqlLockWaits.WaitUntilBlockedAsync(
                _db.ConnectionString, reservationSession, completionSession, "LCK_M_U");
        }
        finally
        {
            hold.Release();
        }

        Assert.Equal(RefundStatus.Failed, (await completion).Status);

        var reserved = await reservation;
        Assert.Equal(RefundRequestStatus.Created, reserved.Status);
        Assert.Equal(RefundStatus.Succeeded, reserved.Refund!.Status);

        Assert.Equal(RefundStatus.Failed, (await _db.ReadRefundAsync(pendingId))!.Status);
        Assert.Equal(50m, await _db.ReservedAsync(payment.Id));
    }

    [Fact]
    public async Task ReservationHoldingThePaymentLock_DelaysACompletion_AndCountsThePendingAmount()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        var pendingId = await CreatePendingRefundAsync(payment.Id, 60m);
        var hold = Gate.HoldAfter(RefundQueryTags.LockPaymentForReservation);
        var seen = Gate.SessionsOf(RefundQueryTags.LockPaymentForCompletion).Length;

        var reservation = RefundAsync(payment.Id, Guid.NewGuid(), 50m);
        var completion = Task.FromResult<RefundDto>(null!);

        try
        {
            var reservationSession = (await hold.WaitUntilHeldAsync())[0];

            completion = CompleteAsync(pendingId, new PaymentProviderRefundResult.Failed("Refund.Declined", null));
            var completionSession = await WaitForNextSessionAsync(RefundQueryTags.LockPaymentForCompletion, seen);

            await SqlLockWaits.WaitUntilBlockedAsync(
                _db.ConnectionString, completionSession, reservationSession, "LCK_M_U");
        }
        finally
        {
            hold.Release();
        }

        // The reservation summed while the 60 were still pending: 60 + 50 > 100.
        var refused = await reservation;
        RefundAssert.RefusedAsExceeding(refused, 50m);
        Assert.Equal(RefundStatus.Failed, (await completion).Status);

        var refunds = await _db.ReadRefundsAsync(payment.Id);
        Assert.Equal(2, refunds.Count);
        Assert.All(refunds, refund => Assert.Equal(RefundStatus.Failed, refund.Status));
        Assert.Equal(0m, await _db.ReservedAsync(payment.Id));

        await RefundAssert.SingleFailedEventAsync(_db, pendingId, "Refund.Declined");
        await RefundAssert.SingleFailedEventAsync(
            _db, refused.Refund!.RefundId, RefundRejectionCodes.ExceedsRefundableAmount);
    }
}
