using System.Net;
using ECommerce.Contracts.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using ECommerce.PaymentService.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// RefundService on a real SQL Server: a refund is reserved as pending
/// before the provider is called, only an authoritative answer completes it,
/// every unclear outcome keeps the amount reserved, and repeating a request
/// with the same refund id never refunds twice.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundServiceTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly RefundTestDatabase _db = new(sqlServer.CreateConnectionString(nameof(RefundServiceTests)));
    private readonly FakeProvider _provider = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    public Task InitializeAsync() => _db.MigrateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<RefundRequestResult> RefundAsync(
        Guid paymentId,
        Guid refundId,
        decimal amount,
        string currency = "EUR",
        CancellationToken cancellationToken = default) =>
        _db.UseServiceAsync(_provider, _clock, service =>
            service.RequestRefundAsync(paymentId, refundId, amount, currency, cancellationToken));

    private Task<RefundDto> CompleteAsync(Guid refundId, PaymentProviderRefundResult result) =>
        _db.UseServiceAsync(_provider, _clock, service => service.CompleteAsync(refundId, result));

    [Fact]
    public async Task LockQuery_RunsAsWritten_WithAParameter_AndMaterializesThePayment()
    {
        var payment = await _db.SeedPaymentAsync(amount: 80m, currency: "USD");

        var result = await RefundAsync(payment.Id, Guid.NewGuid(), 80m, "USD");

        // The reservation used the locked payment's amount, currency, status
        // and provider payment id: the entity was materialized from SELECT *.
        Assert.Equal(RefundRequestStatus.Created, result.Status);
        Assert.Equal(RefundStatus.Succeeded, result.Refund!.Status);
        var request = Assert.Single(_provider.RefundRequests);
        Assert.Equal(payment.ProviderPaymentId, request.ProviderPaymentId);

        var (_, _, sql) = Assert.Single(
            _db.Gate.Commands,
            command => command.Tag == RefundQueryTags.LockPaymentForReservation);

        Assert.Contains("SELECT * FROM [Payments] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = @", sql);
        Assert.Equal(1, CountOf(sql, "SELECT"));
        Assert.DoesNotContain(payment.Id.ToString(), sql, StringComparison.OrdinalIgnoreCase);

        Assert.Single(_db.Gate.Commands, command => command.Tag == RefundQueryTags.LockPaymentForCompletion);
        Assert.Single(_db.Gate.Commands, command => command.Tag == RefundQueryTags.SumReserved);
        Assert.Single(_db.Gate.Commands, command => command.Tag == SqlCommandGate.RefundUpdate);
    }

    [Fact]
    public async Task ProviderTimeout_KeepsTheRefundPendingAndReserved_AndARetryCompletesIt()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();

        // HttpClient reports its own timeout as a cancellation the caller did not ask for.
        _provider.FailNextRefund(new TaskCanceledException("Timed out.", new TimeoutException()));

        var first = await RefundAsync(payment.Id, refundId, 60m);

        Assert.Equal(RefundRequestStatus.Created, first.Status);
        Assert.Equal(RefundStatus.Pending, first.Refund!.Status);
        Assert.Null(first.Refund.CompletedAtUtc);
        Assert.Equal(60m, await _db.ReservedAsync(payment.Id));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));

        // The pending amount stays reserved.
        var tooMuch = await RefundAsync(payment.Id, Guid.NewGuid(), 40.01m);
        RefundAssert.RefusedAsExceeding(tooMuch, 40.01m);
        Assert.Equal(60m, await _db.ReservedAsync(payment.Id));

        var retry = await RefundAsync(payment.Id, refundId, 60m);

        Assert.Equal(RefundRequestStatus.Existing, retry.Status);
        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.NotNull(retry.Refund.CompletedAtUtc);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Single(await _db.ReadRefundsAsync(payment.Id), refund => refund.Id == refundId);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task ProviderUnavailable_KeepsThePendingRefund_AndARetryCompletesIt()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new HttpRequestException(
            "Service unavailable.", null, HttpStatusCode.ServiceUnavailable));

        var first = await RefundAsync(payment.Id, refundId, 25m);
        var retry = await RefundAsync(payment.Id, refundId, 25m);

        Assert.Equal(RefundStatus.Pending, first.Refund!.Status);
        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Equal(2, _provider.RefundCalls);
    }

    [Fact]
    public async Task LostProviderResponse_IsRecovered_WithoutASecondFinancialEffect()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.LoseNextRefundResponse(new HttpRequestException("Connection reset."));

        var first = await RefundAsync(payment.Id, refundId, 100m);

        Assert.Equal(RefundStatus.Pending, first.Refund!.Status);
        Assert.Equal(1, _provider.FinancialEffects);

        var retry = await RefundAsync(payment.Id, refundId, 100m);

        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Equal(100m, _provider.RefundedAmount);
    }

    [Fact]
    public async Task UntrustworthyProviderAnswer_KeepsThePendingRefund()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new PaymentProviderProtocolException("Answer for another refund."));

        var result = await RefundAsync(payment.Id, refundId, 10m);

        Assert.Equal(RefundStatus.Pending, result.Refund!.Status);
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(refundId))!.Status);
    }

    [Fact]
    public async Task CallerCancellation_IsRethrown_AndTheReservedRefundIsRecoveredByARetry()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        var providerCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _provider.BeforeRefund = async cancellationToken =>
        {
            providerCalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };

        using var caller = new CancellationTokenSource();
        var request = RefundAsync(payment.Id, refundId, 30m, cancellationToken: caller.Token);

        await providerCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(0, _provider.FinancialEffects);

        _provider.BeforeRefund = null;
        var retry = await RefundAsync(payment.Id, refundId, 30m);

        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
    }

    [Fact]
    public async Task ProviderSucceeded_ButTheFinalUpdateFailed_StaysPending_AndARetryCompletesIt()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _db.Gate.FailNext(SqlCommandGate.RefundUpdate, new InvalidOperationException("Database unavailable."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => RefundAsync(payment.Id, refundId, 50m));

        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Equal(50m, await _db.ReservedAsync(payment.Id));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));

        var retry = await RefundAsync(payment.Id, refundId, 50m);

        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Equal(50m, _provider.RefundedAmount);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task OutboxInsertFailure_RollsBackTheCompletion_AndARetryCompletesIt()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _db.Gate.FailNext(SqlCommandGate.OutboxInsert, new InvalidOperationException("Database unavailable."));

        await Assert.ThrowsAnyAsync<Exception>(() => RefundAsync(payment.Id, refundId, 50m));

        // The terminal status and its event are one unit: neither was stored.
        var stored = await _db.ReadRefundAsync(refundId);
        Assert.Equal(RefundStatus.Pending, stored!.Status);
        Assert.Null(stored.CompletedAtUtc);
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
        Assert.Equal(50m, await _db.ReservedAsync(payment.Id));

        var retry = await RefundAsync(payment.Id, refundId, 50m);

        Assert.Equal(RefundStatus.Succeeded, retry.Refund!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task Completion_WritesOneEvent_WithTheRefundAndOrderData()
    {
        var payment = await _db.SeedPaymentAsync(amount: 80m);
        var refundId = Guid.NewGuid();

        var result = await RefundAsync(payment.Id, refundId, 30.55m);

        Assert.Equal(RefundStatus.Succeeded, result.Refund!.Status);
        var outcome = Assert.Single(await _db.ReadOutcomeEventsAsync(refundId));
        Assert.Equal("RefundSucceeded", outcome.Message.Type);
        Assert.Equal("refund.succeeded", outcome.Message.RoutingKey);
        Assert.Equal(_clock.GetUtcNow(), outcome.Message.OccurredAtUtc);
        Assert.Null(outcome.Message.ProcessedAtUtc);

        var succeeded = outcome.Succeeded!;
        Assert.Equal(outcome.Message.Id, succeeded.MessageId);
        Assert.Equal(refundId, succeeded.RefundId);
        Assert.Equal(payment.Id, succeeded.PaymentId);
        Assert.Equal(payment.OrderId, succeeded.OrderId);
        Assert.Equal(30.55m, succeeded.Amount);
        Assert.Equal("EUR", succeeded.Currency);
        Assert.Equal(DateTimeKind.Utc, succeeded.CompletedAtUtc.Kind);
        Assert.Equal(result.Refund.CompletedAtUtc!.Value.UtcDateTime, succeeded.CompletedAtUtc);
    }

    [Fact]
    public async Task ExceedingRequest_IsStoredAsFailed_WithOneEvent_AndDoesNotConsumeTheBalance()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        await RefundAsync(payment.Id, Guid.NewGuid(), 60m);
        var refusedId = Guid.NewGuid();
        var calls = _provider.RefundCalls;

        var refused = await RefundAsync(payment.Id, refusedId, 50m);

        RefundAssert.RefusedAsExceeding(refused, 50m);
        var stored = await _db.ReadRefundAsync(refusedId);
        Assert.Equal(RefundStatus.Failed, stored!.Status);
        Assert.Null(stored.ProviderRefundId);
        Assert.Equal(_clock.GetUtcNow(), stored.CompletedAtUtc);
        Assert.Equal(calls, _provider.RefundCalls);
        Assert.Equal(60m, await _db.ReservedAsync(payment.Id));

        var outcome = Assert.Single(await _db.ReadOutcomeEventsAsync(refusedId));
        Assert.Equal(payment.OrderId, outcome.Failed!.OrderId);
        Assert.Equal(RefundRejectionCodes.ExceedsRefundableAmount, outcome.Failed.FailureCode);

        // Repeating the refused id returns the stored decision: no provider call, no new event.
        var repeated = await RefundAsync(payment.Id, refusedId, 50m);

        Assert.Equal(RefundRequestStatus.Existing, repeated.Status);
        Assert.Equal(refused.Refund, repeated.Refund);
        Assert.Equal(calls, _provider.RefundCalls);
        await RefundAssert.SingleFailedEventAsync(_db, refusedId, RefundRejectionCodes.ExceedsRefundableAmount);

        // The refused amount was never reserved: the remaining 40 can still be refunded.
        var rest = await RefundAsync(payment.Id, Guid.NewGuid(), 40m);

        Assert.Equal(RefundStatus.Succeeded, rest.Refund!.Status);
        Assert.Equal(100m, await _db.ReservedAsync(payment.Id));
        Assert.Equal(100m, _provider.RefundedAmount);
    }

    [Fact]
    public async Task ExceedingRequest_WhoseEventCannotBeStored_StoresNothing()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        var refusedId = Guid.NewGuid();
        _db.Gate.FailNext(SqlCommandGate.OutboxInsert, new InvalidOperationException("Database unavailable."));

        await Assert.ThrowsAnyAsync<Exception>(() => RefundAsync(payment.Id, refusedId, 100.01m));

        Assert.Null(await _db.ReadRefundAsync(refusedId));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refusedId));

        var retry = await RefundAsync(payment.Id, refusedId, 100.01m);

        RefundAssert.RefusedAsExceeding(retry, 100.01m);
        await RefundAssert.SingleFailedEventAsync(_db, refusedId, RefundRejectionCodes.ExceedsRefundableAmount);
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Fact]
    public async Task AuthoritativeFailure_IsFinal_AndReleasesTheReservedAmount()
    {
        var payment = await _db.SeedPaymentAsync();
        var declinedId = Guid.NewGuid();
        _provider.RefundDecision = (refundId, _) => refundId == declinedId
            ? new PaymentProviderRefundResult.Failed("Refund.Declined", "fake_re_declined")
            : null;

        var declined = await RefundAsync(payment.Id, declinedId, 100m);

        Assert.Equal(RefundRequestStatus.Created, declined.Status);
        Assert.Equal(RefundStatus.Failed, declined.Refund!.Status);
        Assert.Equal("Refund.Declined", declined.Refund.FailureCode);
        Assert.NotNull(declined.Refund.CompletedAtUtc);
        Assert.Equal(0m, await _db.ReservedAsync(payment.Id));

        // The same id stays failed; a new id can refund the full amount.
        var repeated = await RefundAsync(payment.Id, declinedId, 100m);
        var full = await RefundAsync(payment.Id, Guid.NewGuid(), 100m);

        Assert.Equal(RefundStatus.Failed, repeated.Refund!.Status);
        Assert.Equal(RefundStatus.Succeeded, full.Refund!.Status);
        Assert.Equal(100m, await _db.ReservedAsync(payment.Id));
        await RefundAssert.SingleFailedEventAsync(_db, declinedId, "Refund.Declined");
        await RefundAssert.SingleSucceededEventAsync(_db, full.Refund.RefundId);
    }

    [Fact]
    public async Task RepeatedRequest_ForAFinalRefund_ReturnsItWithoutCallingTheProvider()
    {
        var payment = await _db.SeedPaymentAsync();
        var succeededId = Guid.NewGuid();
        var failedId = Guid.NewGuid();
        _provider.RefundDecision = (refundId, _) => refundId == failedId
            ? new PaymentProviderRefundResult.Failed("Refund.Declined", null)
            : null;

        var succeeded = await RefundAsync(payment.Id, succeededId, 10m);
        var failed = await RefundAsync(payment.Id, failedId, 10m);
        var calls = _provider.RefundCalls;

        var succeededAgain = await RefundAsync(payment.Id, succeededId, 10m);
        var failedAgain = await RefundAsync(payment.Id, failedId, 10m);

        Assert.Equal(RefundRequestStatus.Existing, succeededAgain.Status);
        Assert.Equal(succeeded.Refund, succeededAgain.Refund);
        Assert.Equal(RefundRequestStatus.Existing, failedAgain.Status);
        Assert.Equal(failed.Refund, failedAgain.Refund);
        Assert.Equal(calls, _provider.RefundCalls);
        await RefundAssert.SingleSucceededEventAsync(_db, succeededId);
        await RefundAssert.SingleFailedEventAsync(_db, failedId, "Refund.Declined");
    }

    [Theory]
    [InlineData(11, "EUR", false)]
    [InlineData(10, "USD", false)]
    [InlineData(10, "EUR", true)]
    public async Task SameRefundIdWithOtherParameters_IsRejected_AndNothingChanges(
        decimal amount,
        string currency,
        bool otherPayment)
    {
        var payment = await _db.SeedPaymentAsync();
        var other = await _db.SeedPaymentAsync(currency: currency);
        var refundId = Guid.NewGuid();
        await RefundAsync(payment.Id, refundId, 10m);
        var stored = await _db.ReadRefundAsync(refundId);
        var calls = _provider.RefundCalls;

        var result = await RefundAsync(otherPayment ? other.Id : payment.Id, refundId, amount, currency);

        Assert.Equal(RefundRequestStatus.ParametersMismatch, result.Status);
        Assert.Null(result.Refund);
        Assert.Equivalent(stored, await _db.ReadRefundAsync(refundId));
        Assert.Empty(await _db.ReadRefundsAsync(other.Id));
        Assert.Equal(calls, _provider.RefundCalls);
    }

    [Fact]
    public async Task PendingRefund_IsResumedOnlyWithTheSameParameters()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new HttpRequestException("Unavailable."));
        await RefundAsync(payment.Id, refundId, 10m);

        var mismatch = await RefundAsync(payment.Id, refundId, 20m);

        Assert.Equal(RefundRequestStatus.ParametersMismatch, mismatch.Status);
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(1, _provider.RefundCalls);
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
    }

    [Fact]
    public async Task UnknownPayment_IsNotFound()
    {
        var refundId = Guid.NewGuid();

        var result = await RefundAsync(Guid.NewGuid(), refundId, 10m);

        Assert.Equal(RefundRequestStatus.PaymentNotFound, result.Status);
        Assert.Null(await _db.ReadRefundAsync(refundId));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Failed)]
    public async Task PaymentThatHasNotSucceeded_IsNotRefundable(PaymentStatus status)
    {
        var payment = await _db.SeedPaymentAsync(status: status);

        var result = await RefundAsync(payment.Id, Guid.NewGuid(), 10m);

        Assert.Equal(RefundRequestStatus.PaymentNotRefundable, result.Status);
        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Fact]
    public async Task OtherCurrency_IsRejected_AndCurrencyIsCaseInsensitive()
    {
        var payment = await _db.SeedPaymentAsync();

        var other = await RefundAsync(payment.Id, Guid.NewGuid(), 10m, "USD");
        var lowerCase = await RefundAsync(payment.Id, Guid.NewGuid(), 10m, "eur");

        Assert.Equal(RefundRequestStatus.CurrencyMismatch, other.Status);
        Assert.Equal(RefundRequestStatus.Created, lowerCase.Status);
        Assert.Equal("EUR", lowerCase.Refund!.Currency);
    }

    [Fact]
    public async Task PartialRefunds_UpToTheExactAmount_ThenTheRestIsRefused()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);

        var results = new List<RefundRequestResult>();
        foreach (var amount in new[] { 30m, 45.50m, 24.50m })
            results.Add(await RefundAsync(payment.Id, Guid.NewGuid(), amount));

        var beyond = await RefundAsync(payment.Id, Guid.NewGuid(), 0.01m);

        Assert.All(results, result => Assert.Equal(RefundStatus.Succeeded, result.Refund!.Status));
        RefundAssert.RefusedAsExceeding(beyond, 0.01m);
        Assert.Equal(100m, await _db.ReservedAsync(payment.Id));
        Assert.Equal(100m, _provider.RefundedAmount);
        await RefundAssert.SingleFailedEventAsync(
            _db, beyond.Refund!.RefundId, RefundRejectionCodes.ExceedsRefundableAmount);

        var stored = await _db.ReadPaymentAsync(payment.Id);
        Assert.Equal(PaymentStatus.Succeeded, stored.Status);
        Assert.Equal(100m, stored.Amount);
    }

    [Fact]
    public async Task RefundAfterThePaymentDeadline_IsAllowed()
    {
        var payment = await _db.SeedPaymentAsync(expiresAtUtc: DateTimeOffset.UtcNow.AddDays(-1));

        var result = await RefundAsync(payment.Id, Guid.NewGuid(), 100m);

        Assert.Equal(RefundStatus.Succeeded, result.Refund!.Status);
    }

    [Fact]
    public async Task FinalStatus_IsNeverOverwritten()
    {
        var payment = await _db.SeedPaymentAsync();
        var succeededId = Guid.NewGuid();
        var failedId = Guid.NewGuid();
        _provider.RefundDecision = (refundId, _) => refundId == failedId
            ? new PaymentProviderRefundResult.Failed("Refund.Declined", null)
            : null;
        await RefundAsync(payment.Id, succeededId, 10m);
        await RefundAsync(payment.Id, failedId, 10m);
        var succeeded = await _db.ReadRefundAsync(succeededId);
        var failed = await _db.ReadRefundAsync(failedId);

        var overSucceeded = await CompleteAsync(
            succeededId, new PaymentProviderRefundResult.Failed("Refund.Declined", null));
        var overFailed = await CompleteAsync(
            failedId, new PaymentProviderRefundResult.Succeeded("fake_re_late"));

        Assert.Equal(RefundStatus.Succeeded, overSucceeded.Status);
        Assert.Equal(RefundStatus.Failed, overFailed.Status);
        Assert.Equivalent(succeeded, await _db.ReadRefundAsync(succeededId));
        Assert.Equivalent(failed, await _db.ReadRefundAsync(failedId));

        // A completion that changed nothing announces nothing.
        await RefundAssert.SingleSucceededEventAsync(_db, succeededId);
        await RefundAssert.SingleFailedEventAsync(_db, failedId, "Refund.Declined");
    }

    public static TheoryData<string, int, decimal, string?, string?, bool> InconsistentRows() => new()
    {
        // description, status (0 Pending, 1 Succeeded, 2 Failed), amount,
        // provider refund id, failure code, has completion time
        { "Amount not positive", 0, 0m, null, null, false },
        { "Unknown status", 3, 10m, null, null, true },
        { "Pending with completion time", 0, 10m, null, null, true },
        { "Pending with a provider refund id", 0, 10m, "fake_re_1", null, false },
        { "Pending with a failure code", 0, 10m, null, "Refund.Declined", false },
        { "Succeeded without completion time", 1, 10m, "fake_re_2", null, false },
        { "Succeeded without provider refund id", 1, 10m, null, null, true },
        { "Succeeded with a failure code", 1, 10m, "fake_re_3", "Refund.Declined", true },
        { "Failed without failure code", 2, 10m, null, null, true },
        { "Failed without completion time", 2, 10m, null, "Refund.Declined", false }
    };

    [Theory]
    [MemberData(nameof(InconsistentRows))]
    public async Task CheckConstraints_RejectInconsistentRows(
        string description,
        int status,
        decimal amount,
        string? providerRefundId,
        string? failureCode,
        bool completed)
    {
        var payment = await _db.SeedPaymentAsync();
        DateTimeOffset? completedAtUtc = completed ? DateTimeOffset.UtcNow : null;

        await using var db = _db.CreateDbContext();

        var exception = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO [Refunds] ([Id], [PaymentId], [Amount], [Currency], [Status], [CreatedAtUtc], [CompletedAtUtc], [ProviderRefundId], [FailureCode])
            VALUES ({Guid.NewGuid()}, {payment.Id}, {amount}, 'EUR', {status}, SYSDATETIMEOFFSET(),
                    {completedAtUtc}, {providerRefundId}, {failureCode})
            """));

        Assert.True(exception.Number == 547, $"{description}: {exception.Message}");
        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
    }

    [Fact]
    public async Task CheckConstraints_AcceptConsistentRows()
    {
        var payment = await _db.SeedPaymentAsync();
        await using var db = _db.CreateDbContext();
        DateTimeOffset? now = DateTimeOffset.UtcNow;

        foreach (var (status, providerRefundId, failureCode, completedAtUtc) in new (int, string?, string?, DateTimeOffset?)[]
                 {
                     (0, null, null, null),
                     (1, "fake_re_ok", null, now),
                     (2, null, "Refund.Declined", now),
                     (2, "fake_re_failed", "Refund.Declined", now)
                 })
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO [Refunds] ([Id], [PaymentId], [Amount], [Currency], [Status], [CreatedAtUtc], [CompletedAtUtc], [ProviderRefundId], [FailureCode])
                VALUES ({Guid.NewGuid()}, {payment.Id}, {1m}, 'EUR', {status}, SYSDATETIMEOFFSET(),
                        {completedAtUtc}, {providerRefundId}, {failureCode})
                """);
        }

        Assert.Equal(4, (await _db.ReadRefundsAsync(payment.Id)).Count);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;

        for (var index = text.IndexOf(value, StringComparison.OrdinalIgnoreCase);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.OrdinalIgnoreCase))
        {
            count++;
        }

        return count;
    }
}
