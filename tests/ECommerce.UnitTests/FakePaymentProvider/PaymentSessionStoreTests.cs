namespace ECommerce.UnitTests.FakePaymentProvider;

/// <summary>
/// The fake provider creates exactly one session per payment id, also under
/// concurrent requests, and refuses to reuse an id with other parameters.
/// Sessions are kept in memory only and are lost when the provider restarts.
/// </summary>
public sealed class PaymentSessionStoreTests
{
    [Fact]
    public void GetOrCreate_SameIdTwice_ReturnsTheSameSession()
    {
        var store = new PaymentSessionStore();
        var paymentId = Guid.NewGuid();

        var first = store.GetOrCreate(paymentId, 10m, "EUR");
        var second = store.GetOrCreate(paymentId, 10m, "EUR");

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Same(first, store.GetById(first.Id));
    }

    [Fact]
    public async Task GetOrCreate_Concurrent_CreatesOneSession()
    {
        var store = new PaymentSessionStore();
        var paymentId = Guid.NewGuid();
        using var start = new ManualResetEventSlim();

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return store.GetOrCreate(paymentId, 10m, "EUR");
            }))
            .ToArray();

        start.Set();
        var sessions = await Task.WhenAll(tasks);

        Assert.Single(sessions.Select(session => session!.Id).Distinct());
    }

    [Theory]
    [InlineData(11, "EUR")]
    [InlineData(10, "USD")]
    public void GetOrCreate_SameIdWithOtherParameters_IsRefused(decimal amount, string currency)
    {
        var store = new PaymentSessionStore();
        var paymentId = Guid.NewGuid();
        var original = store.GetOrCreate(paymentId, 10m, "EUR");

        var reuse = store.GetOrCreate(paymentId, amount, currency);

        Assert.Null(reuse);
        Assert.Equal(10m, store.GetById(original!.Id)!.Amount);
    }
}
