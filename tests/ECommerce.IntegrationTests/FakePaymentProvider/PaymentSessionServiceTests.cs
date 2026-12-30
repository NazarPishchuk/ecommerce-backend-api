using System.Collections.Concurrent;
using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Services;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.FakePaymentProvider;

/// <summary>
/// Completing a provider session: the status and the deadline are checked
/// atomically, a terminal status never changes, and the webhook always
/// carries the session's committed terminal status, also when it is sent
/// again after a delivery failure. Every webhook is checked to be sent after
/// the commit, with no transaction holding the session.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentSessionServiceTests : IClassFixture<FakeProviderDatabaseFixture>
{
    private static readonly IConfiguration Configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FakePaymentProvider:PublicBaseUrl"] = "http://provider.test"
        })
        .Build();

    private readonly FakeProviderDatabase _db;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly RecordingWebhookSender _webhooks;

    public PaymentSessionServiceTests(FakeProviderDatabaseFixture fixture)
    {
        _db = fixture.Database;
        _webhooks = new RecordingWebhookSender(_db);
    }

    private Task<T> UseServiceAsync<T>(Func<PaymentSessionService, Task<T>> action) =>
        _db.UseStoreAsync(_clock, store =>
            action(new PaymentSessionService(store, _webhooks, Configuration)));

    private Task<CreatePaymentSessionResult> CreateAsync(DateTimeOffset deadline) =>
        UseServiceAsync(service => service.CreateSessionAsync(
            new CreatePaymentSessionDto
            {
                PaymentId = Guid.NewGuid(),
                Amount = 10m,
                Currency = "EUR",
                ExpiresAtUtc = deadline
            },
            CancellationToken.None));

    private Task<SessionCompletionResult> CompleteAsync(string id, bool succeeded) =>
        UseServiceAsync(service =>
            service.CompleteSessionAsync(id, succeeded, CancellationToken.None));

    private async Task<(string Id, DateTimeOffset Deadline)> CreateSessionAsync()
    {
        var deadline = _clock.GetUtcNow().AddMinutes(30);
        var result = await CreateAsync(deadline);

        Assert.Equal(SessionCreationStatus.Created, result.Status);
        return (result.Session!.ProviderPaymentId, deadline);
    }

    [Fact]
    public async Task CreateSession_AfterDeadline_IsRefusedWithoutSession()
    {
        var result = await CreateAsync(_clock.GetUtcNow());

        Assert.Equal(SessionCreationStatus.Expired, result.Status);
        Assert.Null(result.Session);
    }

    [Fact]
    public async Task Succeed_BeforeDeadline_CompletesAndReportsSuccess()
    {
        var (id, deadline) = await CreateSessionAsync();
        _clock.SetUtcNow(deadline.AddTicks(-1));

        var result = await CompleteAsync(id, true);

        Assert.Equal(SessionCompletionResult.Completed, result);
        var session = await _db.ReadSessionAsync(id);
        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);
        Assert.Equal(_clock.GetUtcNow(), session.PaidAt);
        var sent = Assert.Single(_webhooks.Sent);
        Assert.Equal(FakePaymentStatus.Succeeded, sent.Status);
        Assert.Equal(_clock.GetUtcNow(), sent.PaidAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Succeed_AtOrAfterDeadline_FailsTheSessionAndReportsTheFailure(int secondsAfterDeadline)
    {
        // The session was created in time; the customer (or a delayed
        // response that handed out the URL late) tries to pay after it.
        var (id, deadline) = await CreateSessionAsync();
        _clock.SetUtcNow(deadline.AddSeconds(secondsAfterDeadline));

        var result = await CompleteAsync(id, true);

        Assert.Equal(SessionCompletionResult.Expired, result);
        await AssertFailedAndReportedAsync(id);
    }

    [Fact]
    public async Task Succeed_WhenTheDeadlinePassesWhileWaitingForTheDatabase_FailsTheSession()
    {
        var (id, deadline) = await CreateSessionAsync();
        _clock.SetUtcNow(deadline.AddTicks(-1));
        await using var sessionLock = await _db.LockSessionAsync(id);

        var completion = CompleteAsync(id, true);
        await SqlLockWaits.WaitForWaitersAsync(_db.ConnectionString, 1);
        _clock.SetUtcNow(deadline);
        await sessionLock.ReleaseAsync();

        Assert.Equal(
            SessionCompletionResult.Expired,
            await completion.WaitAsync(TimeSpan.FromSeconds(30)));
        await AssertFailedAndReportedAsync(id);
    }

    private async Task AssertFailedAndReportedAsync(string id)
    {
        var session = await _db.ReadSessionAsync(id);
        Assert.Equal(FakePaymentStatus.Failed, session.Status);
        Assert.Null(session.PaidAt);
        var sent = Assert.Single(_webhooks.Sent);
        Assert.Equal(FakePaymentStatus.Failed, sent.Status);
        Assert.Null(sent.PaidAt);
    }

    [Fact]
    public async Task Fail_AfterDeadline_FailsTheSession()
    {
        var (id, deadline) = await CreateSessionAsync();
        _clock.SetUtcNow(deadline.AddMinutes(1));

        var result = await CompleteAsync(id, false);

        Assert.Equal(SessionCompletionResult.Completed, result);
        Assert.Equal(FakePaymentStatus.Failed, (await _db.ReadSessionAsync(id)).Status);
    }

    [Fact]
    public async Task UnknownSession_IsNotFound_AndNothingIsReported()
    {
        Assert.Equal(SessionCompletionResult.NotFound, await CompleteAsync("fake_missing", true));
        Assert.Empty(_webhooks.Sent);
    }

    [Fact]
    public async Task SucceededSession_AfterDeadline_KeepsItsResultAndResendsIt()
    {
        var (id, deadline) = await CreateSessionAsync();
        await CompleteAsync(id, true);
        var paidAt = (await _db.ReadSessionAsync(id)).PaidAt;
        _clock.SetUtcNow(deadline.AddHours(1));

        var resend = await CompleteAsync(id, true);
        var fail = await CompleteAsync(id, false);

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, resend);
        Assert.Equal(SessionCompletionResult.Conflict, fail);
        var session = await _db.ReadSessionAsync(id);
        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);
        Assert.NotNull(paidAt);
        Assert.Equal(paidAt, session.PaidAt);
        Assert.Equal(2, _webhooks.Sent.Count);
        Assert.All(_webhooks.Sent, sent =>
        {
            Assert.Equal(FakePaymentStatus.Succeeded, sent.Status);
            Assert.Equal(paidAt, sent.PaidAt);
        });
    }

    [Fact]
    public async Task WebhookDeliveryFailure_KeepsTheSuccessAndARetryAfterTheDeadlineResendsIt()
    {
        var (id, deadline) = await CreateSessionAsync();
        _webhooks.FailNextSends(1);

        await Assert.ThrowsAsync<HttpRequestException>(() => CompleteAsync(id, true));

        Assert.Equal(FakePaymentStatus.Succeeded, (await _db.ReadSessionAsync(id)).Status);

        // The retry button resends the stored result, even after the deadline.
        _clock.SetUtcNow(deadline.AddMinutes(10));
        var retry = await CompleteAsync(id, true);

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, retry);
        Assert.Equal(FakePaymentStatus.Succeeded, (await _db.ReadSessionAsync(id)).Status);
        var delivered = Assert.Single(_webhooks.Sent);
        Assert.Equal(FakePaymentStatus.Succeeded, delivered.Status);
        Assert.NotNull(delivered.PaidAt);
    }

    [Fact]
    public async Task WebhookDeliveryFailure_OfAnExpiredSession_IsResentAsFailure()
    {
        var (id, deadline) = await CreateSessionAsync();
        _clock.SetUtcNow(deadline);
        _webhooks.FailNextSends(1);

        await Assert.ThrowsAsync<HttpRequestException>(() => CompleteAsync(id, true));

        var retry = await CompleteAsync(id, false);
        var lateSuccess = await CompleteAsync(id, true);

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, retry);
        Assert.Equal(SessionCompletionResult.Conflict, lateSuccess);
        await AssertFailedAndReportedAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCompletions_EndInOneTerminalStatusReportedConsistently(
        bool deadlinePassesWhileWaiting)
    {
        var (id, deadline) = await CreateSessionAsync();
        _clock.SetUtcNow(deadline.AddTicks(-1));
        await using var sessionLock = await _db.LockSessionAsync(id);

        var attempts = Enumerable.Range(0, 12)
            .Select(i => CompleteAsync(id, succeeded: i % 3 != 0))
            .ToArray();

        // All requests really overlap: each one waits for the session row.
        await SqlLockWaits.WaitForWaitersAsync(_db.ConnectionString, attempts.Length);

        if (deadlinePassesWhileWaiting)
            _clock.SetUtcNow(deadline);

        await sessionLock.ReleaseAsync();
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(results, r => r is SessionCompletionResult.Completed or SessionCompletionResult.Expired);
        var session = await _db.ReadSessionAsync(id);
        Assert.NotEqual(FakePaymentStatus.Pending, session.Status);
        Assert.Equal(
            results.Count(r => r != SessionCompletionResult.Conflict),
            _webhooks.Sent.Count);
        Assert.All(_webhooks.Sent, sent =>
        {
            Assert.Equal(session.Status, sent.Status);
            Assert.Equal(session.PaidAt, sent.PaidAt);
        });

        if (deadlinePassesWhileWaiting)
            Assert.Equal(FakePaymentStatus.Failed, session.Status);

        if (session.Status == FakePaymentStatus.Succeeded)
            Assert.True(session.PaidAt < deadline);
        else
            Assert.Null(session.PaidAt);
    }

    private sealed class RecordingWebhookSender(FakeProviderDatabase db) : IPaymentWebhookSender
    {
        private int _failuresLeft;

        public ConcurrentQueue<SentWebhook> Sent { get; } = new();

        public void FailNextSends(int count) => _failuresLeft = count;

        public async Task SendAsync(PaymentSession session, CancellationToken cancellationToken)
        {
            // Fails if the sender's transaction were still open.
            var committed = await db.ReadUnlockedSessionAsync(session.Id);
            Assert.Equal(committed, (session.Status, session.PaidAt));

            if (Interlocked.Decrement(ref _failuresLeft) >= 0)
                throw new HttpRequestException("PaymentService is unavailable.");

            Sent.Enqueue(new SentWebhook(session.PaymentId, session.Status, session.PaidAt));
        }
    }

    private sealed record SentWebhook(Guid PaymentId, FakePaymentStatus Status, DateTimeOffset? PaidAt);
}
