using System.Collections.Concurrent;
using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Services;
using Microsoft.Extensions.Configuration;

namespace ECommerce.UnitTests.FakePaymentProvider;

/// <summary>
/// Completing a provider session: the status and the deadline are checked
/// atomically, a terminal status never changes, and the webhook always
/// carries the session's terminal status, also when it is sent again after
/// a delivery failure.
/// </summary>
public sealed class PaymentSessionServiceTests
{
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly RecordingWebhookSender _webhooks = new();
    private readonly PaymentSessionService _service;
    private readonly PaymentSessionStore _store;

    public PaymentSessionServiceTests()
    {
        _store = new PaymentSessionStore(_clock);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FakePaymentProvider:PublicBaseUrl"] = "http://provider.test"
            })
            .Build();

        _service = new PaymentSessionService(_store, _webhooks, configuration, _clock);
    }

    private (PaymentSession Session, DateTimeOffset Deadline) CreateSession()
    {
        var deadline = _clock.Now.AddMinutes(30);
        var result = _service.CreateSession(new CreatePaymentSessionDto
        {
            PaymentId = Guid.NewGuid(),
            Amount = 10m,
            Currency = "EUR",
            ExpiresAtUtc = deadline
        });

        Assert.Equal(SessionCreationStatus.Created, result.Status);
        return (_store.GetById(result.Session!.ProviderPaymentId)!, deadline);
    }

    [Fact]
    public void CreateSession_AfterDeadline_IsRefusedWithoutSession()
    {
        var result = _service.CreateSession(new CreatePaymentSessionDto
        {
            PaymentId = Guid.NewGuid(),
            Amount = 10m,
            Currency = "EUR",
            ExpiresAtUtc = _clock.Now
        });

        Assert.Equal(SessionCreationStatus.Expired, result.Status);
        Assert.Null(result.Session);
    }

    [Fact]
    public async Task Succeed_BeforeDeadline_CompletesAndReportsSuccess()
    {
        var (session, deadline) = CreateSession();
        _clock.Now = deadline.AddTicks(-1);

        var result = await _service.CompleteSessionAsync(session.Id, true, CancellationToken.None);

        Assert.Equal(SessionCompletionResult.Completed, result);
        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);
        Assert.Equal(_clock.Now.UtcDateTime, session.PaidAt);
        Assert.Equal(FakePaymentStatus.Succeeded, Assert.Single(_webhooks.Sent).Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Succeed_AtOrAfterDeadline_FailsTheSessionAndReportsTheFailure(int secondsAfterDeadline)
    {
        // The session was created in time; the customer (or a delayed
        // response that handed out the URL late) tries to pay after it.
        var (session, deadline) = CreateSession();
        _clock.Now = deadline.AddSeconds(secondsAfterDeadline);

        var result = await _service.CompleteSessionAsync(session.Id, true, CancellationToken.None);

        Assert.Equal(SessionCompletionResult.Expired, result);
        Assert.Equal(FakePaymentStatus.Failed, session.Status);
        Assert.Null(session.PaidAt);
        var sent = Assert.Single(_webhooks.Sent);
        Assert.Equal(FakePaymentStatus.Failed, sent.Status);
        Assert.Null(sent.PaidAt);
    }

    [Fact]
    public async Task Fail_AfterDeadline_FailsTheSession()
    {
        var (session, deadline) = CreateSession();
        _clock.Now = deadline.AddMinutes(1);

        var result = await _service.CompleteSessionAsync(session.Id, false, CancellationToken.None);

        Assert.Equal(SessionCompletionResult.Completed, result);
        Assert.Equal(FakePaymentStatus.Failed, session.Status);
    }

    [Fact]
    public async Task SucceededSession_AfterDeadline_KeepsItsResultAndResendsIt()
    {
        var (session, deadline) = CreateSession();
        await _service.CompleteSessionAsync(session.Id, true, CancellationToken.None);
        var paidAt = session.PaidAt;
        _clock.Now = deadline.AddHours(1);

        var resend = await _service.CompleteSessionAsync(session.Id, true, CancellationToken.None);
        var fail = await _service.CompleteSessionAsync(session.Id, false, CancellationToken.None);

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, resend);
        Assert.Equal(SessionCompletionResult.Conflict, fail);
        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);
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
        var (session, deadline) = CreateSession();
        _webhooks.FailNextSends(1);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            _service.CompleteSessionAsync(session.Id, true, CancellationToken.None));

        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);

        // The retry button resends the stored result, even after the deadline.
        _clock.Now = deadline.AddMinutes(10);
        var retry = await _service.CompleteSessionAsync(session.Id, true, CancellationToken.None);

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, retry);
        Assert.Equal(FakePaymentStatus.Succeeded, session.Status);
        var delivered = Assert.Single(_webhooks.Sent);
        Assert.Equal(FakePaymentStatus.Succeeded, delivered.Status);
        Assert.NotNull(delivered.PaidAt);
    }

    [Fact]
    public async Task WebhookDeliveryFailure_OfAnExpiredSession_IsResentAsFailure()
    {
        var (session, deadline) = CreateSession();
        _clock.Now = deadline;
        _webhooks.FailNextSends(1);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            _service.CompleteSessionAsync(session.Id, true, CancellationToken.None));

        var retry = await _service.CompleteSessionAsync(session.Id, false, CancellationToken.None);
        var lateSuccess = await _service.CompleteSessionAsync(session.Id, true, CancellationToken.None);

        Assert.Equal(SessionCompletionResult.AlreadyCompleted, retry);
        Assert.Equal(SessionCompletionResult.Conflict, lateSuccess);
        Assert.Equal(FakePaymentStatus.Failed, session.Status);
        Assert.Equal(FakePaymentStatus.Failed, Assert.Single(_webhooks.Sent).Status);
    }

    [Fact]
    public async Task ConcurrentCompletions_EndInOneTerminalStatusReportedConsistently()
    {
        for (var round = 0; round < 20; round++)
        {
            _webhooks.Sent.Clear();
            var (session, deadline) = CreateSession();
            _clock.Now = deadline.AddTicks(-1);
            using var start = new ManualResetEventSlim();

            var attempts = Enumerable.Range(0, 12)
                .Select(i => Task.Run(async () =>
                {
                    start.Wait();

                    // One thread moves the clock to the deadline while the
                    // others try to pay or fail the session.
                    if (i == 0)
                    {
                        _clock.Now = deadline;
                        return (SessionCompletionResult?)null;
                    }

                    return await _service.CompleteSessionAsync(
                        session.Id,
                        succeeded: i % 3 != 0,
                        CancellationToken.None);
                }))
                .ToArray();

            start.Set();
            var results = (await Task.WhenAll(attempts)).OfType<SessionCompletionResult>().ToList();

            Assert.Single(results, r => r is SessionCompletionResult.Completed or SessionCompletionResult.Expired);
            Assert.NotEqual(FakePaymentStatus.Pending, session.Status);
            Assert.All(_webhooks.Sent, sent => Assert.Equal(session.Status, sent.Status));

            if (session.Status == FakePaymentStatus.Succeeded)
            {
                Assert.True(new DateTimeOffset(session.PaidAt!.Value) < deadline);
            }
            else
            {
                Assert.Null(session.PaidAt);
            }

            _clock.Now = DateTimeOffset.UtcNow;
        }
    }

    private sealed class RecordingWebhookSender : IPaymentWebhookSender
    {
        private int _failuresLeft;

        public ConcurrentQueue<SentWebhook> Sent { get; private set; } = new();

        public void FailNextSends(int count) => _failuresLeft = count;

        public Task SendAsync(PaymentSession session, CancellationToken cancellationToken)
        {
            if (Interlocked.Decrement(ref _failuresLeft) >= 0)
                throw new HttpRequestException("PaymentService is unavailable.");

            Sent.Enqueue(new SentWebhook(session.PaymentId, session.Status, session.PaidAt));
            return Task.CompletedTask;
        }
    }

    private sealed record SentWebhook(Guid PaymentId, FakePaymentStatus Status, DateTime? PaidAt);
}
