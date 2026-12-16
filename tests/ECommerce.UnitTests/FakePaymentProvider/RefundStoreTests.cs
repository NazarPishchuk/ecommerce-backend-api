using ECommerce.FakePaymentProvider.Configuration;
using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using Microsoft.Extensions.Options;

namespace ECommerce.UnitTests.FakePaymentProvider;

/// <summary>
/// The fake provider decides every refund once, idempotently by the
/// merchant's refund id, and never refunds more than the paid amount, also
/// under concurrent requests. Business refusals are stored as failed refunds.
/// </summary>
public sealed class RefundStoreTests
{
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

    private PaymentSessionStore CreateStore(decimal? declinedAmount = null) =>
        new(_clock, Options.Create(new FakeProviderOptions
        {
            MerchantApiKey = new string('k', 32),
            Refunds = new RefundSimulationOptions { DeclinedAmount = declinedAmount }
        }));

    private PaymentSession CreateSession(
        PaymentSessionStore store,
        decimal amount = 100m,
        string currency = "EUR",
        FakePaymentStatus status = FakePaymentStatus.Succeeded)
    {
        var session = store.GetOrCreate(
            Guid.NewGuid(),
            amount,
            currency,
            _clock.Now.AddMinutes(30)).Session!;

        session.Status = status;

        return session;
    }

    [Fact]
    public void FullRefund_Succeeds()
    {
        var store = CreateStore();
        var session = CreateSession(store);
        var refundId = Guid.NewGuid();

        var outcome = store.RequestRefund(session.Id, refundId, 100m, "EUR");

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
    public void PartialRefunds_SucceedUpToTheAmount_ThenAreRefused()
    {
        var store = CreateStore();
        var session = CreateSession(store);

        var first = store.RequestRefund(session.Id, Guid.NewGuid(), 30m, "EUR");
        var second = store.RequestRefund(session.Id, Guid.NewGuid(), 70m, "EUR");
        var third = store.RequestRefund(session.Id, Guid.NewGuid(), 0.01m, "EUR");

        Assert.Equal(ProviderRefundStatus.Succeeded, first.Refund!.Status);
        Assert.Equal(ProviderRefundStatus.Succeeded, second.Refund!.Status);
        Assert.Equal(ProviderRefundStatus.Failed, third.Refund!.Status);
        Assert.Equal(RefundFailureCodes.ExceedsRefundableAmount, third.Refund.FailureCode);
        Assert.Equal(3, store.GetRefunds(session.Id).Count);
    }

    [Fact]
    public void FailedRefund_DoesNotConsumeTheAmount()
    {
        var store = CreateStore();
        var session = CreateSession(store);

        var tooLarge = store.RequestRefund(session.Id, Guid.NewGuid(), 100.01m, "EUR");
        var full = store.RequestRefund(session.Id, Guid.NewGuid(), 100m, "EUR");

        Assert.Equal(RefundFailureCodes.ExceedsRefundableAmount, tooLarge.Refund!.FailureCode);
        Assert.Equal(ProviderRefundStatus.Succeeded, full.Refund!.Status);
    }

    [Theory]
    [InlineData(FakePaymentStatus.Pending)]
    [InlineData(FakePaymentStatus.Failed)]
    public void SessionThatHasNotSucceeded_IsRefusedAsFailedRefund(FakePaymentStatus status)
    {
        var store = CreateStore();
        var session = CreateSession(store, status: status);

        var outcome = store.RequestRefund(session.Id, Guid.NewGuid(), 10m, "EUR");

        Assert.Equal(RefundRequestStatus.Created, outcome.Status);
        Assert.Equal(ProviderRefundStatus.Failed, outcome.Refund!.Status);
        Assert.Equal(RefundFailureCodes.PaymentNotSucceeded, outcome.Refund.FailureCode);
        Assert.Equal(status, session.Status);
    }

    [Fact]
    public void OtherCurrency_IsRefusedAsFailedRefund()
    {
        var store = CreateStore();
        var session = CreateSession(store);

        var outcome = store.RequestRefund(session.Id, Guid.NewGuid(), 10m, "USD");

        Assert.Equal(RefundFailureCodes.CurrencyMismatch, outcome.Refund!.FailureCode);
    }

    [Fact]
    public void ConfiguredDeclineAmount_IsDeclined_AndIsDisabledByDefault()
    {
        var declining = CreateStore(declinedAmount: 1.23m);
        var declined = declining.RequestRefund(
            CreateSession(declining).Id, Guid.NewGuid(), 1.23m, "EUR");

        Assert.Equal(ProviderRefundStatus.Failed, declined.Refund!.Status);
        Assert.Equal(RefundFailureCodes.Declined, declined.Refund.FailureCode);

        var defaultStore = new PaymentSessionStore(_clock);
        var accepted = defaultStore.RequestRefund(
            CreateSession(defaultStore).Id, Guid.NewGuid(), 1.23m, "EUR");

        Assert.Equal(ProviderRefundStatus.Succeeded, accepted.Refund!.Status);
    }

    [Fact]
    public void RepeatedRequest_ReturnsTheStoredRefund_SucceededOrFailed()
    {
        var store = CreateStore();
        var session = CreateSession(store);
        var succeededId = Guid.NewGuid();
        var failedId = Guid.NewGuid();

        var succeeded = store.RequestRefund(session.Id, succeededId, 100m, "EUR");
        var failed = store.RequestRefund(session.Id, failedId, 1m, "EUR");

        var succeededAgain = store.RequestRefund(session.Id, succeededId, 100m, "EUR");
        var failedAgain = store.RequestRefund(session.Id, failedId, 1m, "EUR");

        Assert.Equal(RefundRequestStatus.Existing, succeededAgain.Status);
        Assert.Same(succeeded.Refund, succeededAgain.Refund);
        Assert.Equal(RefundRequestStatus.Existing, failedAgain.Status);
        Assert.Same(failed.Refund, failedAgain.Refund);
        Assert.Equal(ProviderRefundStatus.Failed, failedAgain.Refund!.Status);
        Assert.Equal(2, store.GetRefunds(session.Id).Count);
    }

    [Theory]
    [InlineData(11, "EUR", false)]
    [InlineData(10, "USD", false)]
    [InlineData(10, "EUR", true)]
    public void SameRefundIdWithOtherParameters_IsRejected(
        decimal amount,
        string currency,
        bool otherSession)
    {
        var store = CreateStore();
        var session = CreateSession(store);
        var other = CreateSession(store);
        var refundId = Guid.NewGuid();
        store.RequestRefund(session.Id, refundId, 10m, "EUR");

        var outcome = store.RequestRefund(
            otherSession ? other.Id : session.Id,
            refundId,
            amount,
            currency);

        Assert.Equal(RefundRequestStatus.ParametersMismatch, outcome.Status);
        Assert.Null(outcome.Refund);
        Assert.Single(store.GetRefunds(session.Id));
        Assert.Empty(store.GetRefunds(other.Id));
    }

    [Fact]
    public void UnknownPayment_IsNotFound_AndNothingIsStored()
    {
        var store = CreateStore();
        var refundId = Guid.NewGuid();

        var outcome = store.RequestRefund("fake_missing", refundId, 10m, "EUR");

        Assert.Equal(RefundRequestStatus.PaymentNotFound, outcome.Status);
        Assert.Empty(store.GetRefunds("fake_missing"));

        // The id was not used: it can still be used for a real payment.
        var session = CreateSession(store);
        Assert.Equal(
            RefundRequestStatus.Created,
            store.RequestRefund(session.Id, refundId, 10m, "EUR").Status);
    }

    [Fact]
    public void RefundAfterTheSessionDeadline_IsAllowed_AndDoesNotChangeTheSession()
    {
        var store = CreateStore();
        var session = CreateSession(store);
        _clock.Now = session.ExpiresAtUtc.AddDays(1);

        var outcome = store.RequestRefund(session.Id, Guid.NewGuid(), 40m, "EUR");

        Assert.Equal(ProviderRefundStatus.Succeeded, outcome.Refund!.Status);
        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);
        Assert.Equal(100m, session.Amount);
    }

    [Fact]
    public async Task ConcurrentRefundsWithDifferentIds_NeverExceedTheAmount()
    {
        var store = CreateStore();
        var session = CreateSession(store);
        using var start = new ManualResetEventSlim();

        var tasks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return store.RequestRefund(session.Id, Guid.NewGuid(), 10m, "EUR");
            }))
            .ToArray();

        start.Set();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Equal(10, outcomes.Count(o => o.Refund!.Status == ProviderRefundStatus.Succeeded));
        Assert.Equal(22, outcomes.Count(o => o.Refund!.FailureCode == RefundFailureCodes.ExceedsRefundableAmount));
        Assert.Equal(
            100m,
            store.GetRefunds(session.Id)
                .Where(refund => refund.Status == ProviderRefundStatus.Succeeded)
                .Sum(refund => refund.Amount));
    }

    [Fact]
    public async Task ConcurrentRequestsWithTheSameId_DecideTheRefundOnce()
    {
        var store = CreateStore();
        var session = CreateSession(store);
        var refundId = Guid.NewGuid();
        using var start = new ManualResetEventSlim();

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return store.RequestRefund(session.Id, refundId, 60m, "EUR");
            }))
            .ToArray();

        start.Set();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Single(outcomes, o => o.Status == RefundRequestStatus.Created);
        Assert.Single(outcomes.Select(o => o.Refund!.Id).Distinct());
        Assert.Single(store.GetRefunds(session.Id));
    }
}
