using ECommerce.FakePaymentProvider.Entities;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.FakePaymentProvider;

/// <summary>
/// The fake provider creates exactly one session per payment id, also under
/// concurrent requests, refuses to reuse an id with other parameters
/// (including the deadline) and creates no new session after its deadline.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentSessionStoreTests(FakeProviderDatabaseFixture fixture)
    : IClassFixture<FakeProviderDatabaseFixture>
{
    private readonly FakeProviderDatabase _db = fixture.Database;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private DateTimeOffset Deadline => _clock.GetUtcNow().AddMinutes(30);

    private Task<SessionCreation> GetOrCreateAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset deadline) =>
        _db.UseStoreAsync(_clock, store =>
            store.GetOrCreateAsync(paymentId, amount, currency, deadline, returnUrl: null, CancellationToken.None));

    [Fact]
    public async Task GetOrCreate_SameIdTwice_ReturnsTheSameSession()
    {
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;

        var first = await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);
        var second = await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);

        Assert.Equal(SessionCreationStatus.Created, first.Status);
        Assert.Equal(SessionCreationStatus.Existing, second.Status);
        Assert.Equivalent(first.Session, second.Session);
        Assert.Equivalent(first.Session, await _db.ReadSessionAsync(first.Session!.Id));
        Assert.Equal(deadline, second.Session!.ExpiresAtUtc);
    }

    [Fact]
    public async Task GetById_MatchesTheIdExactly()
    {
        var session = (await GetOrCreateAsync(Guid.NewGuid(), 10m, "EUR", Deadline)).Session!;

        Task<PaymentSession?> FindAsync(string id) =>
            _db.UseStoreAsync(_clock, store => store.GetByIdAsync(id, CancellationToken.None));

        Assert.NotNull(await FindAsync(session.Id));
        Assert.Null(await FindAsync(session.Id.ToUpperInvariant()));
        Assert.Null(await FindAsync(session.Id + " "));
    }

    [Fact]
    public async Task GetOrCreate_Concurrent_CreatesOneSession()
    {
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 16)
            .Select(async _ =>
            {
                await start.Task;
                return await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);
            })
            .ToArray();

        start.SetResult();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(results, result => result.Status == SessionCreationStatus.Created);
        Assert.Equal(15, results.Count(result => result.Status == SessionCreationStatus.Existing));
        Assert.Single(results.Select(result => result.Session!.Id).Distinct());
        Assert.Equal(1, await _db.CountSessionsAsync(paymentId));
    }

    [Theory]
    [InlineData(11, "EUR", 0)]
    [InlineData(10, "USD", 0)]
    [InlineData(10, "EUR", 1)]
    [InlineData(10, "EUR", -1)]
    public async Task GetOrCreate_SameIdWithOtherParameters_IsRefused(
        decimal amount,
        string currency,
        int deadlineShiftMinutes)
    {
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;
        var original = await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);

        var reuse = await GetOrCreateAsync(
            paymentId,
            amount,
            currency,
            deadline.AddMinutes(deadlineShiftMinutes));

        Assert.Equal(SessionCreationStatus.ParametersMismatch, reuse.Status);
        Assert.Null(reuse.Session);
        var stored = await _db.ReadSessionAsync(original.Session!.Id);
        Assert.Equal(10m, stored.Amount);
        Assert.Equal("EUR", stored.Currency);
        Assert.Equal(deadline, stored.ExpiresAtUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GetOrCreate_NewSessionAtOrAfterDeadline_IsNotCreated(int secondsAfterDeadline)
    {
        var paymentId = Guid.NewGuid();
        var deadline = _clock.GetUtcNow().AddSeconds(-secondsAfterDeadline);

        var result = await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);

        Assert.Equal(SessionCreationStatus.Expired, result.Status);
        Assert.Null(result.Session);

        // Still nothing to return for this id once the deadline is gone.
        Assert.Equal(
            SessionCreationStatus.Expired,
            (await GetOrCreateAsync(paymentId, 10m, "EUR", deadline)).Status);
        Assert.Equal(0, await _db.CountSessionsAsync(paymentId));
    }

    [Fact]
    public async Task GetOrCreate_NewSessionOneTickBeforeDeadline_IsCreated()
    {
        var result = await GetOrCreateAsync(
            Guid.NewGuid(),
            10m,
            "EUR",
            _clock.GetUtcNow().AddTicks(1));

        Assert.Equal(SessionCreationStatus.Created, result.Status);
    }

    [Fact]
    public async Task GetOrCreate_ExistingSessionAfterDeadline_IsReturnedUnchanged()
    {
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;
        var created = await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);
        _clock.SetUtcNow(deadline.AddMinutes(5));

        var repeat = await GetOrCreateAsync(paymentId, 10m, "EUR", deadline);

        Assert.Equal(SessionCreationStatus.Existing, repeat.Status);
        Assert.Equivalent(created.Session, repeat.Session);
        Assert.Equal(FakePaymentStatus.Pending, repeat.Session!.Status);
        Assert.Equal(deadline, repeat.Session.ExpiresAtUtc);
    }
}
