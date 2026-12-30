using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.FakePaymentProvider;

/// <summary>
/// The fake provider decides every refund once, idempotently by the
/// merchant's refund id, and never refunds more than the paid amount, also
/// under concurrent requests. Business refusals are stored as failed refunds.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundStoreTests(FakeProviderDatabaseFixture fixture)
    : IClassFixture<FakeProviderDatabaseFixture>
{
    private readonly FakeProviderDatabase _db = fixture.Database;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private Task<PaymentSession> CreateSessionAsync(
        FakePaymentStatus status = FakePaymentStatus.Succeeded) =>
        _db.SeedSessionAsync(_clock.GetUtcNow(), status: status);

    private Task<RefundRequestOutcome> RefundAsync(
        string sessionId,
        Guid refundId,
        decimal amount,
        string currency = "EUR",
        decimal? declinedAmount = null) =>
        _db.UseStoreAsync(
            _clock,
            store => store.RequestRefundAsync(
                sessionId, refundId, amount, currency, CancellationToken.None),
            declinedAmount);

    [Fact]
    public async Task FullRefund_Succeeds()
    {
        var session = await CreateSessionAsync();
        var refundId = Guid.NewGuid();

        var outcome = await RefundAsync(session.Id, refundId, 100m);

        Assert.Equal(RefundRequestStatus.Created, outcome.Status);
        var refund = outcome.Refund!;
        Assert.Equal(ProviderRefundStatus.Succeeded, refund.Status);
        Assert.Equal(refundId, refund.RefundId);
        Assert.Equal(session.Id, refund.ProviderPaymentId);
        Assert.Equal(100m, refund.Amount);
        Assert.Null(refund.FailureCode);
        Assert.StartsWith("fake_re_", refund.Id);
    }

    [Fact]
    public async Task PartialRefunds_SucceedUpToTheAmount_ThenAreRefused()
    {
        var session = await CreateSessionAsync();

        var first = await RefundAsync(session.Id, Guid.NewGuid(), 30m);
        var second = await RefundAsync(session.Id, Guid.NewGuid(), 70m);
        var third = await RefundAsync(session.Id, Guid.NewGuid(), 0.01m);

        Assert.Equal(ProviderRefundStatus.Succeeded, first.Refund!.Status);
        Assert.Equal(ProviderRefundStatus.Succeeded, second.Refund!.Status);
        Assert.Equal(ProviderRefundStatus.Failed, third.Refund!.Status);
        Assert.Equal(RefundFailureCodes.ExceedsRefundableAmount, third.Refund.FailureCode);
        Assert.Equal(3, (await _db.ReadRefundsAsync(session.Id)).Count);
    }

    [Fact]
    public async Task FailedRefund_DoesNotConsumeTheAmount()
    {
        var session = await CreateSessionAsync();

        var tooLarge = await RefundAsync(session.Id, Guid.NewGuid(), 100.01m);
        var full = await RefundAsync(session.Id, Guid.NewGuid(), 100m);

        Assert.Equal(RefundFailureCodes.ExceedsRefundableAmount, tooLarge.Refund!.FailureCode);
        Assert.Equal(ProviderRefundStatus.Succeeded, full.Refund!.Status);
    }

    [Theory]
    [InlineData(FakePaymentStatus.Pending)]
    [InlineData(FakePaymentStatus.Failed)]
    public async Task SessionThatHasNotSucceeded_IsRefusedAsFailedRefund(FakePaymentStatus status)
    {
        var session = await CreateSessionAsync(status);

        var outcome = await RefundAsync(session.Id, Guid.NewGuid(), 10m);

        Assert.Equal(RefundRequestStatus.Created, outcome.Status);
        Assert.Equal(ProviderRefundStatus.Failed, outcome.Refund!.Status);
        Assert.Equal(RefundFailureCodes.PaymentNotSucceeded, outcome.Refund.FailureCode);
        Assert.Equal(status, (await _db.ReadSessionAsync(session.Id)).Status);
    }

    [Fact]
    public async Task OtherCurrency_IsRefusedAsFailedRefund()
    {
        var session = await CreateSessionAsync();

        var outcome = await RefundAsync(session.Id, Guid.NewGuid(), 10m, "USD");

        Assert.Equal(RefundFailureCodes.CurrencyMismatch, outcome.Refund!.FailureCode);
    }

    [Fact]
    public async Task ConfiguredDeclineAmount_IsDeclined_AndIsDisabledByDefault()
    {
        var declined = await RefundAsync(
            (await CreateSessionAsync()).Id, Guid.NewGuid(), 1.23m, declinedAmount: 1.23m);

        Assert.Equal(ProviderRefundStatus.Failed, declined.Refund!.Status);
        Assert.Equal(RefundFailureCodes.Declined, declined.Refund.FailureCode);

        var accepted = await RefundAsync(
            (await CreateSessionAsync()).Id, Guid.NewGuid(), 1.23m);

        Assert.Equal(ProviderRefundStatus.Succeeded, accepted.Refund!.Status);
    }

    [Fact]
    public async Task RepeatedRequest_ReturnsTheStoredRefund_SucceededOrFailed()
    {
        var session = await CreateSessionAsync();
        var succeededId = Guid.NewGuid();
        var failedId = Guid.NewGuid();

        var succeeded = await RefundAsync(session.Id, succeededId, 100m);
        var failed = await RefundAsync(session.Id, failedId, 1m);

        var succeededAgain = await RefundAsync(session.Id, succeededId, 100m);
        var failedAgain = await RefundAsync(session.Id, failedId, 1m);

        Assert.Equal(RefundRequestStatus.Existing, succeededAgain.Status);
        Assert.Equivalent(succeeded.Refund, succeededAgain.Refund);
        Assert.Equal(RefundRequestStatus.Existing, failedAgain.Status);
        Assert.Equivalent(failed.Refund, failedAgain.Refund);
        Assert.Equal(ProviderRefundStatus.Failed, failedAgain.Refund!.Status);
        Assert.Equal(2, (await _db.ReadRefundsAsync(session.Id)).Count);
    }

    [Theory]
    [InlineData(11, "EUR", false)]
    [InlineData(10, "USD", false)]
    [InlineData(10, "EUR", true)]
    public async Task SameRefundIdWithOtherParameters_IsRejected(
        decimal amount,
        string currency,
        bool otherSession)
    {
        var session = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        var refundId = Guid.NewGuid();
        await RefundAsync(session.Id, refundId, 10m);

        var outcome = await RefundAsync(
            otherSession ? other.Id : session.Id,
            refundId,
            amount,
            currency);

        Assert.Equal(RefundRequestStatus.ParametersMismatch, outcome.Status);
        Assert.Null(outcome.Refund);
        Assert.Single(await _db.ReadRefundsAsync(session.Id));
        Assert.Empty(await _db.ReadRefundsAsync(other.Id));
    }

    [Fact]
    public async Task UnknownPayment_IsNotFound_AndNothingIsStored()
    {
        var refundId = Guid.NewGuid();

        var outcome = await RefundAsync("fake_missing", refundId, 10m);

        Assert.Equal(RefundRequestStatus.PaymentNotFound, outcome.Status);
        Assert.Empty(await _db.ReadRefundsAsync("fake_missing"));

        // The id was not used: it can still be used for a real payment.
        var session = await CreateSessionAsync();
        Assert.Equal(
            RefundRequestStatus.Created,
            (await RefundAsync(session.Id, refundId, 10m)).Status);
    }

    [Fact]
    public async Task RefundAfterTheSessionDeadline_IsAllowed_AndDoesNotChangeTheSession()
    {
        var session = await CreateSessionAsync();
        _clock.SetUtcNow(session.ExpiresAtUtc.AddDays(1));

        var outcome = await RefundAsync(session.Id, Guid.NewGuid(), 40m);

        Assert.Equal(ProviderRefundStatus.Succeeded, outcome.Refund!.Status);
        Assert.Equivalent(session, await _db.ReadSessionAsync(session.Id));
    }

    [Fact]
    public async Task ConcurrentRefundsWithDifferentIds_NeverExceedTheAmount()
    {
        var session = await CreateSessionAsync();

        var outcomes = await RunOverlappingAsync(
            [session],
            Enumerable.Range(0, 32)
                .Select<int, Func<Task<RefundRequestOutcome>>>(_ =>
                    () => RefundAsync(session.Id, Guid.NewGuid(), 10m)));

        Assert.Equal(10, outcomes.Count(o => o.Refund!.Status == ProviderRefundStatus.Succeeded));
        Assert.Equal(22, outcomes.Count(o => o.Refund!.FailureCode == RefundFailureCodes.ExceedsRefundableAmount));
        Assert.Equal(
            100m,
            (await _db.ReadRefundsAsync(session.Id))
                .Where(refund => refund.Status == ProviderRefundStatus.Succeeded)
                .Sum(refund => refund.Amount));
    }

    [Fact]
    public async Task ConcurrentRequestsWithTheSameId_DecideTheRefundOnce()
    {
        var session = await CreateSessionAsync();
        var refundId = Guid.NewGuid();

        var outcomes = await RunOverlappingAsync(
            [session],
            Enumerable.Range(0, 16)
                .Select<int, Func<Task<RefundRequestOutcome>>>(_ =>
                    () => RefundAsync(session.Id, refundId, 60m)));

        Assert.Single(outcomes, o => o.Status == RefundRequestStatus.Created);
        Assert.Equal(15, outcomes.Count(o => o.Status == RefundRequestStatus.Existing));
        Assert.Single(outcomes.Select(o => o.Refund!.Id).Distinct());
        Assert.Single(await _db.ReadRefundsAsync(session.Id));
    }

    [Fact]
    public async Task ConcurrentRequestsWithTheSameId_ForTwoPayments_RefundOnlyOne()
    {
        // The payments have separate row locks: the refund id itself must
        // keep the second refund out.
        var first = await CreateSessionAsync();
        var second = await CreateSessionAsync();
        var refundId = Guid.NewGuid();

        var outcomes = await RunOverlappingAsync(
            [first, second],
            [
                () => RefundAsync(first.Id, refundId, 60m),
                () => RefundAsync(second.Id, refundId, 60m)
            ]);

        Assert.Single(outcomes, o => o.Status == RefundRequestStatus.Created);
        Assert.Single(outcomes, o => o.Status == RefundRequestStatus.ParametersMismatch);
        Assert.Single((await _db.ReadRefundsAsync(first.Id))
            .Concat(await _db.ReadRefundsAsync(second.Id)));
    }

    /// <summary>
    /// Runs the requests so that they really overlap: all of them wait for a
    /// session row held by the test before any of them can decide.
    /// </summary>
    private async Task<RefundRequestOutcome[]> RunOverlappingAsync(
        PaymentSession[] sessions,
        IEnumerable<Func<Task<RefundRequestOutcome>>> requests)
    {
        var locks = new List<FakeProviderDatabase.SessionLock>();

        try
        {
            foreach (var session in sessions)
                locks.Add(await _db.LockSessionAsync(session.Id));

            var tasks = requests.Select(request => request()).ToArray();
            await SqlLockWaits.WaitForWaitersAsync(_db.ConnectionString, tasks.Length);
            await Task.WhenAll(locks.Select(sessionLock => sessionLock.ReleaseAsync()));

            return await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            foreach (var sessionLock in locks)
                await sessionLock.DisposeAsync();
        }
    }
}
