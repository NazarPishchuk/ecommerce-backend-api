using System.Text;
using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.Contracts.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Messaging;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using ECommerce.PaymentService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// The <c>refund.requested</c> handler on a real SQL Server. There is no
/// inbox: the refund id decides. Every test asserts the stored refund rows,
/// the provider's financial effects and the outcome events in the outbox
/// (exactly one per final refund id).
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundRequestedHandlerTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly RefundTestDatabase _db = new(sqlServer.CreateConnectionString(nameof(RefundRequestedHandlerTests)));
    private readonly FakeProvider _provider = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    public Task InitializeAsync() => _db.MigrateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static RefundRequested Command(
        Payment payment,
        Guid refundId,
        decimal amount,
        string currency = "EUR",
        int? orderId = null) =>
        new(Guid.NewGuid(), refundId, payment.Id, orderId ?? payment.OrderId, amount, currency, DateTime.UtcNow);

    private Task<RefundCommandDisposition> HandleAsync(RefundRequested command, TimeSpan? timeout = null) =>
        Task.Run(async () =>
        {
            await using var db = _db.CreateDbContext();
            var handler = CreateHandler(db, timeout);

            return await handler.HandleAsync(
                command.MessageId.ToString(),
                nameof(RefundRequested),
                JsonSerializer.SerializeToUtf8Bytes(command),
                CancellationToken.None);
        });

    private RefundRequestedHandler CreateHandler(PaymentDbContext db, TimeSpan? timeout = null) =>
        new(
            db,
            new RefundService(db, _provider, _clock, NullLogger<RefundService>.Instance),
            Options.Create(new RefundRequestsOptions
            {
                ProviderCallTimeout = timeout ?? TimeSpan.FromSeconds(30)
            }),
            NullLogger<RefundRequestedHandler>.Instance);

    [Fact]
    public async Task SameMessageTwice_RefundsOnce_AndAnnouncesOnce()
    {
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);

        var first = await HandleAsync(command);
        var calls = _provider.RefundCalls;
        var second = await HandleAsync(command);

        Assert.Equal(RefundCommandDisposition.Ack, first);
        Assert.Equal(RefundCommandDisposition.Ack, second);
        Assert.Equal(calls, _provider.RefundCalls);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Single(await _db.ReadRefundsAsync(payment.Id));
        await RefundAssert.SingleSucceededEventAsync(_db, command.RefundId);

        var outcome = Assert.Single(await _db.ReadOutcomeEventsAsync(command.RefundId));
        Assert.Equal(payment.OrderId, outcome.Succeeded!.OrderId);
    }

    [Fact]
    public async Task OtherMessageIds_ForTheSameRefundId_RefundOnce_AndAnnounceOnce()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();

        var results = new List<RefundCommandDisposition>();
        for (var i = 0; i < 3; i++)
            results.Add(await HandleAsync(Command(payment, refundId, 40m)));

        Assert.All(results, result => Assert.Equal(RefundCommandDisposition.Ack, result));
        Assert.Equal(1, _provider.RefundCalls);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.Single(await _db.ReadRefundsAsync(payment.Id));
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task ConcurrentCommands_ForTheSameRefundId_WaitForThePaymentLock_AndRefundOnce()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        var hold = _db.Gate.HoldAfter(RefundQueryTags.LockPaymentForReservation);
        var seen = _db.Gate.SessionsOf(RefundQueryTags.LockPaymentForReservation).Length;

        var first = HandleAsync(Command(payment, refundId, 25m));
        var second = Task.FromResult(RefundCommandDisposition.DeadLetter);

        try
        {
            var firstSession = (await hold.WaitUntilHeldAsync())[0];

            second = HandleAsync(Command(payment, refundId, 25m));
            var secondSession = (await _db.Gate.WaitForSessionsAsync(
                RefundQueryTags.LockPaymentForReservation, seen + 2))[seen + 1];

            await SqlLockWaits.WaitUntilBlockedAsync(_db.ConnectionString, secondSession, firstSession, "LCK_M_U");
            Assert.False(second.IsCompleted);
        }
        finally
        {
            hold.Release();
        }

        Assert.Equal(RefundCommandDisposition.Ack, await first);
        Assert.Equal(RefundCommandDisposition.Ack, await second);

        // Many more, unsynchronized, with new message ids.
        var more = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => HandleAsync(Command(payment, refundId, 25m))));

        Assert.All(more, result => Assert.Equal(RefundCommandDisposition.Ack, result));
        Assert.Single(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task RepeatedCommands_ForADeclinedRefund_AreAcknowledgedWithoutTheProvider()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.RefundDecision = (_, _) => new PaymentProviderRefundResult.Failed("Refund.Declined", null);

        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refundId, 30m)));
        var calls = _provider.RefundCalls;

        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refundId, 30m)));
        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refundId, 30m)));

        Assert.Equal(calls, _provider.RefundCalls);
        Assert.Equal(RefundStatus.Failed, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(0m, await _db.ReservedAsync(payment.Id));
        await RefundAssert.SingleFailedEventAsync(_db, refundId, "Refund.Declined");
    }

    [Fact]
    public async Task RepeatedCommands_ForASucceededRefund_AreAcknowledgedWithoutTheProvider()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();

        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refundId, 30m)));
        var calls = _provider.RefundCalls;

        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refundId, 30m)));

        Assert.Equal(calls, _provider.RefundCalls);
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task UnknownProviderOutcome_IsRetried_AndTheNextCommandCompletesThePendingRefund()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.FailNextRefund(new TaskCanceledException("Timed out.", new TimeoutException()));

        var first = await HandleAsync(Command(payment, refundId, 60m));

        Assert.Equal(RefundCommandDisposition.Retry, first);
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(60m, await _db.ReservedAsync(payment.Id));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));

        var retry = await HandleAsync(Command(payment, refundId, 60m));

        Assert.Equal(RefundCommandDisposition.Ack, retry);
        Assert.Equal(RefundStatus.Succeeded, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Equal(1, _provider.FinancialEffects);
        Assert.All(_provider.RefundRequests, request => Assert.Equal(refundId, request.RefundId));
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task LostProviderResponse_IsRetried_WithoutASecondFinancialEffect()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.LoseNextRefundResponse(new HttpRequestException("Connection reset."));

        Assert.Equal(RefundCommandDisposition.Retry, await HandleAsync(Command(payment, refundId, 60m)));
        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refundId, 60m)));

        Assert.Equal(2, _provider.RefundCalls);
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task ProviderCallOverTheTimeout_IsRetried_AndTheRefundStaysPending()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        _provider.BeforeRefund = cancellationToken => Task.Delay(Timeout.Infinite, cancellationToken);

        var result = await HandleAsync(Command(payment, refundId, 60m), timeout: TimeSpan.FromMilliseconds(500));

        Assert.Equal(RefundCommandDisposition.Retry, result);
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(refundId))!.Status);
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("payment")]
    public async Task ConflictingParameters_ForAnExistingRefundId_AreDeadLettered_AndNothingChanges(string change)
    {
        var payment = await _db.SeedPaymentAsync();
        var other = await _db.SeedPaymentAsync(currency: change == "currency" ? "USD" : "EUR");
        var refundId = Guid.NewGuid();
        await HandleAsync(Command(payment, refundId, 10m));
        var stored = await _db.ReadRefundAsync(refundId);
        var calls = _provider.RefundCalls;

        var conflicting = change switch
        {
            "amount" => Command(payment, refundId, 11m),
            "currency" => Command(other, refundId, 10m, "USD"),
            _ => Command(other, refundId, 10m)
        };

        Assert.Equal(RefundCommandDisposition.DeadLetter, await HandleAsync(conflicting));

        Assert.Equivalent(stored, await _db.ReadRefundAsync(refundId));
        Assert.Empty(await _db.ReadRefundsAsync(other.Id));
        Assert.Equal(calls, _provider.RefundCalls);
        await RefundAssert.SingleSucceededEventAsync(_db, refundId);
    }

    [Fact]
    public async Task ExceedingCommand_IsStoredAsFailed_AndRedeliveriesAreAcknowledgedWithoutTheProvider()
    {
        var payment = await _db.SeedPaymentAsync(amount: 100m);
        await HandleAsync(Command(payment, Guid.NewGuid(), 70m));
        var refusedId = Guid.NewGuid();
        var command = Command(payment, refusedId, 40m);
        var calls = _provider.RefundCalls;

        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(command));
        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(command));
        Assert.Equal(RefundCommandDisposition.Ack, await HandleAsync(Command(payment, refusedId, 40m)));

        Assert.Equal(calls, _provider.RefundCalls);
        var stored = await _db.ReadRefundAsync(refusedId);
        Assert.Equal(RefundStatus.Failed, stored!.Status);
        Assert.Equal(RefundRejectionCodes.ExceedsRefundableAmount, stored.FailureCode);
        Assert.Equal(70m, await _db.ReservedAsync(payment.Id));
        await RefundAssert.SingleFailedEventAsync(_db, refusedId, RefundRejectionCodes.ExceedsRefundableAmount);
    }

    [Fact]
    public async Task UnknownPayment_IsDeadLettered_AndNothingIsStored()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();
        var command = Command(payment, refundId, 10m) with { PaymentId = Guid.NewGuid() };

        Assert.Equal(RefundCommandDisposition.DeadLetter, await HandleAsync(command));

        Assert.Null(await _db.ReadRefundAsync(refundId));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Fact]
    public async Task OtherOrderThanThePayment_IsDeadLettered_AndNothingIsStored()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();

        Assert.Equal(
            RefundCommandDisposition.DeadLetter,
            await HandleAsync(Command(payment, refundId, 10m, orderId: payment.OrderId + 1000)));

        Assert.Null(await _db.ReadRefundAsync(refundId));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Failed)]
    public async Task PaymentThatHasNotSucceeded_IsDeadLettered_AndNothingIsStored(PaymentStatus status)
    {
        var payment = await _db.SeedPaymentAsync(status: status);
        var refundId = Guid.NewGuid();

        Assert.Equal(RefundCommandDisposition.DeadLetter, await HandleAsync(Command(payment, refundId, 10m)));

        Assert.Null(await _db.ReadRefundAsync(refundId));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Fact]
    public async Task OtherCurrencyThanThePayment_IsDeadLettered_AndNothingIsStored()
    {
        var payment = await _db.SeedPaymentAsync();
        var refundId = Guid.NewGuid();

        Assert.Equal(RefundCommandDisposition.DeadLetter, await HandleAsync(Command(payment, refundId, 10m, "USD")));

        Assert.Null(await _db.ReadRefundAsync(refundId));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(refundId));
        Assert.Equal(0, _provider.RefundCalls);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("header")]
    [InlineData("amount")]
    [InlineData("json")]
    public async Task InvalidDelivery_IsDeadLettered_BeforeAnythingIsRead(string defect)
    {
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), defect == "amount" ? 10.555m : 10m);
        var body = defect == "json"
            ? Encoding.UTF8.GetBytes("{\"MessageId\":")
            : JsonSerializer.SerializeToUtf8Bytes(command);

        await using var db = _db.CreateDbContext();
        var result = await CreateHandler(db).HandleAsync(
            defect == "header" ? Guid.NewGuid().ToString() : command.MessageId.ToString(),
            defect == "type" ? nameof(RefundSucceeded) : nameof(RefundRequested),
            body,
            CancellationToken.None);

        Assert.Equal(RefundCommandDisposition.DeadLetter, result);
        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(0, _provider.RefundCalls);
    }
}
