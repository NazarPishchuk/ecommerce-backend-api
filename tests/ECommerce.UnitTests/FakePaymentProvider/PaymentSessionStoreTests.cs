using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.UnitTests.FakePaymentProvider;

/// <summary>
/// The fake provider creates exactly one session per payment id, also under
/// concurrent requests, refuses to reuse an id with other parameters
/// (including the deadline) and creates no new session after its deadline.
/// Sessions are kept in memory only and are lost when the provider restarts.
/// </summary>
public sealed class PaymentSessionStoreTests
{
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

    private DateTimeOffset Deadline => _clock.Now.AddMinutes(30);

    [Fact]
    public void GetOrCreate_SameIdTwice_ReturnsTheSameSession()
    {
        var store = new PaymentSessionStore(_clock);
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;

        var first = store.GetOrCreate(paymentId, 10m, "EUR", deadline);
        var second = store.GetOrCreate(paymentId, 10m, "EUR", deadline);

        Assert.Equal(SessionCreationStatus.Created, first.Status);
        Assert.Equal(SessionCreationStatus.Existing, second.Status);
        Assert.Same(first.Session, second.Session);
        Assert.Same(first.Session, store.GetById(first.Session!.Id));
        Assert.Equal(deadline, first.Session.ExpiresAtUtc);
    }

    [Fact]
    public async Task GetOrCreate_Concurrent_CreatesOneSession()
    {
        var store = new PaymentSessionStore(_clock);
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;
        using var start = new ManualResetEventSlim();

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return store.GetOrCreate(paymentId, 10m, "EUR", deadline);
            }))
            .ToArray();

        start.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Single(results, result => result.Status == SessionCreationStatus.Created);
        Assert.Single(results.Select(result => result.Session!.Id).Distinct());
    }

    [Theory]
    [InlineData(11, "EUR", 0)]
    [InlineData(10, "USD", 0)]
    [InlineData(10, "EUR", 1)]
    [InlineData(10, "EUR", -1)]
    public void GetOrCreate_SameIdWithOtherParameters_IsRefused(
        decimal amount,
        string currency,
        int deadlineShiftMinutes)
    {
        var store = new PaymentSessionStore(_clock);
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;
        var original = store.GetOrCreate(paymentId, 10m, "EUR", deadline);

        var reuse = store.GetOrCreate(
            paymentId,
            amount,
            currency,
            deadline.AddMinutes(deadlineShiftMinutes));

        Assert.Equal(SessionCreationStatus.ParametersMismatch, reuse.Status);
        Assert.Null(reuse.Session);
        var stored = store.GetById(original.Session!.Id)!;
        Assert.Equal(10m, stored.Amount);
        Assert.Equal(deadline, stored.ExpiresAtUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void GetOrCreate_NewSessionAtOrAfterDeadline_IsNotCreated(int secondsAfterDeadline)
    {
        var store = new PaymentSessionStore(_clock);
        var paymentId = Guid.NewGuid();
        var deadline = _clock.Now.AddSeconds(-secondsAfterDeadline);

        var result = store.GetOrCreate(paymentId, 10m, "EUR", deadline);

        Assert.Equal(SessionCreationStatus.Expired, result.Status);
        Assert.Null(result.Session);

        // Still nothing to return for this id once the deadline is gone.
        Assert.Equal(
            SessionCreationStatus.Expired,
            store.GetOrCreate(paymentId, 10m, "EUR", deadline).Status);
    }

    [Fact]
    public void GetOrCreate_NewSessionOneTickBeforeDeadline_IsCreated()
    {
        var store = new PaymentSessionStore(_clock);

        var result = store.GetOrCreate(
            Guid.NewGuid(),
            10m,
            "EUR",
            _clock.Now.AddTicks(1));

        Assert.Equal(SessionCreationStatus.Created, result.Status);
    }

    [Fact]
    public void GetOrCreate_ExistingSessionAfterDeadline_IsReturnedUnchanged()
    {
        var store = new PaymentSessionStore(_clock);
        var paymentId = Guid.NewGuid();
        var deadline = Deadline;
        var created = store.GetOrCreate(paymentId, 10m, "EUR", deadline);
        _clock.Now = deadline.AddMinutes(5);

        var repeat = store.GetOrCreate(paymentId, 10m, "EUR", deadline);

        Assert.Equal(SessionCreationStatus.Existing, repeat.Status);
        Assert.Same(created.Session, repeat.Session);
        Assert.Equal(FakePaymentStatus.Pending, repeat.Session!.Status);
        Assert.Equal(deadline, repeat.Session.ExpiresAtUtc);
    }
}
