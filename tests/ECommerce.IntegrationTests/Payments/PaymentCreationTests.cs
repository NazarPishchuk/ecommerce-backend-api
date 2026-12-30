using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using PaymentServiceImpl = ECommerce.PaymentService.Services.PaymentService;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// PaymentService creates payments by the caller's payment id: repeated and
/// concurrent requests are idempotent, and an interrupted creation is
/// completed by the next request.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class PaymentCreationTests : IAsyncLifetime
{
    private readonly string _connectionString;

    private readonly FakeProvider _provider = new();

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private readonly DateTimeOffset _deadline;

    private int _nextOrderId = 1;

    public PaymentCreationTests(SqlServerFixture sqlServer)
    {
        _connectionString = sqlServer.CreateConnectionString(nameof(PaymentCreationTests));
        _deadline = _clock.GetUtcNow().AddMinutes(30);
    }

    public async Task InitializeAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private PaymentDbContext CreateDbContext()
    {
        return new PaymentDbContext(
            new DbContextOptionsBuilder<PaymentDbContext>()
                .UseSqlServer(_connectionString)
                .Options);
    }

    private async Task<PaymentCreationResult> CreateAsync(
        Guid paymentId,
        int orderId,
        decimal amount = 25m,
        string currency = "EUR",
        DateTimeOffset? expiresAtUtc = null)
    {
        await using var db = CreateDbContext();
        var service = new PaymentServiceImpl(
            db,
            _provider,
            _clock,
            Options.Create(new StorefrontOptions { BaseUrl = PaymentServiceFactory.StorefrontUrl }));

        return await service.CreatePaymentAsync(
            paymentId,
            orderId,
            amount,
            currency,
            expiresAtUtc ?? _deadline);
    }

    private async Task SetStatusAsync(Guid paymentId, PaymentStatus status)
    {
        await using var db = CreateDbContext();
        await db.Payments
            .Where(payment => payment.Id == paymentId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
    }

    private async Task<int> CountOutboxMessagesAboutAsync(Guid paymentId)
    {
        await using var db = CreateDbContext();
        var id = paymentId.ToString();

        return await db.OutboxMessages.CountAsync(message => message.Payload.Contains(id));
    }

    private async Task<List<Payment>> GetPaymentsAsync(int orderId)
    {
        await using var db = CreateDbContext();

        return await db.Payments
            .AsNoTracking()
            .Where(payment => payment.OrderId == orderId)
            .ToListAsync();
    }

    [Fact]
    public async Task Create_SameIdTwice_ReturnsTheSamePayment()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;

        var first = await CreateAsync(paymentId, orderId);
        var second = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Created, first.Status);
        Assert.Equal(PaymentCreationStatus.Existing, second.Status);
        Assert.Equal(paymentId, first.Payment!.PaymentId);
        Assert.Equal(PaymentStatus.Pending, second.Payment!.Status);
        Assert.Equal(first.Payment.PaymentUrl, second.Payment.PaymentUrl);
        Assert.NotNull(first.Payment.PaymentUrl);
        Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(1, _provider.Calls);
    }

    [Theory]
    [InlineData(1, 0, "EUR")]
    [InlineData(0, 1, "EUR")]
    [InlineData(0, 0, "USD")]
    public async Task Create_SameIdWithOtherParameters_IsRejected(
        int orderIdOffset,
        int amountOffset,
        string currency)
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        _nextOrderId++;
        await CreateAsync(paymentId, orderId, 25m);

        var reuse = await CreateAsync(
            paymentId,
            orderId + orderIdOffset,
            25m + amountOffset,
            currency);

        Assert.Equal(PaymentCreationStatus.ParametersMismatch, reuse.Status);
        Assert.Null(reuse.Payment);
        var payment = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(25m, payment.Amount);
        Assert.Equal("EUR", payment.Currency);
        Assert.Empty(await GetPaymentsAsync(orderId + 1));
    }

    [Fact]
    public async Task Create_AfterProviderFailure_RecoversTheSameSession()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        _provider.FailNextCalls(1);

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateAsync(paymentId, orderId));

        var interrupted = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Null(interrupted.ProviderPaymentId);
        Assert.Null(interrupted.PaymentUrl);

        var retry = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Existing, retry.Status);
        Assert.Equal(PaymentStatus.Pending, retry.Payment!.Status);
        Assert.Equal($"https://provider.test/pay/{paymentId:N}", retry.Payment.PaymentUrl);
        var stored = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(retry.Payment.PaymentUrl, stored.PaymentUrl);
        Assert.NotNull(stored.ProviderPaymentId);
    }

    [Fact]
    public async Task Create_ConcurrentWithSameId_CreatesOnePaymentAndOneSession()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        var sessionsBefore = _provider.SessionCount;

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => CreateAsync(paymentId, orderId))));

        Assert.Single(results, r => r.Status == PaymentCreationStatus.Created);
        Assert.All(results, r => Assert.Equal(paymentId, r.Payment!.PaymentId));
        Assert.Single(results.Select(r => r.Payment!.PaymentUrl).Distinct());
        var stored = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(results[0].Payment!.PaymentUrl, stored.PaymentUrl);
        Assert.Equal(sessionsBefore + 1, _provider.SessionCount);
    }

    [Fact]
    public async Task Create_OtherIdWhileOrderHasActivePayment_IsRejected()
    {
        var orderId = _nextOrderId++;
        var active = Guid.NewGuid();
        await CreateAsync(active, orderId);

        var other = await CreateAsync(Guid.NewGuid(), orderId);

        Assert.Equal(PaymentCreationStatus.OrderHasAnotherActivePayment, other.Status);
        Assert.Equal(active, Assert.Single(await GetPaymentsAsync(orderId)).Id);
    }

    [Theory]
    [InlineData(PaymentStatus.Failed)]
    [InlineData(PaymentStatus.Succeeded)]
    public async Task Create_ForFinishedAttempt_ReturnsItsStatusWithoutUrl(PaymentStatus status)
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        await CreateAsync(paymentId, orderId);

        await using (var db = CreateDbContext())
        {
            await db.Payments
                .Where(payment => payment.Id == paymentId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
        }

        var result = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Existing, result.Status);
        Assert.Equal(status, result.Payment!.Status);
        Assert.Null(result.Payment.PaymentUrl);
    }

    [Fact]
    public async Task Create_NewIdAfterFailedAttempt_CreatesNewPayment()
    {
        var orderId = _nextOrderId++;
        var failed = Guid.NewGuid();
        await CreateAsync(failed, orderId);

        await using (var db = CreateDbContext())
        {
            await db.Payments
                .Where(payment => payment.Id == failed)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PaymentStatus.Failed));
        }

        var next = await CreateAsync(Guid.NewGuid(), orderId);

        Assert.Equal(PaymentCreationStatus.Created, next.Status);
        Assert.Equal(2, (await GetPaymentsAsync(orderId)).Count);
    }

    // ---- Payment deadline -------------------------------------------------

    [Fact]
    public async Task Create_SendsTheSameDeadlineToTheProviderAndStoresIt()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;

        var result = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Created, result.Status);
        Assert.Equal(_deadline, _provider.Deadlines[paymentId]);
        Assert.Equal(_deadline, Assert.Single(await GetPaymentsAsync(orderId)).ExpiresAtUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Create_NewPaymentAtOrAfterDeadline_IsExpiredWithoutRowOrProviderCall(int secondsAfterNow)
    {
        var orderId = _nextOrderId++;

        var result = await CreateAsync(
            Guid.NewGuid(),
            orderId,
            expiresAtUtc: _clock.GetUtcNow().AddSeconds(secondsAfterNow));

        Assert.Equal(PaymentCreationStatus.Expired, result.Status);
        Assert.Null(result.Payment);
        Assert.Empty(await GetPaymentsAsync(orderId));
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public async Task Create_NewPaymentOneTickBeforeDeadline_IsCreated()
    {
        var result = await CreateAsync(
            Guid.NewGuid(),
            _nextOrderId++,
            expiresAtUtc: _clock.GetUtcNow().AddTicks(1));

        Assert.Equal(PaymentCreationStatus.Created, result.Status);
        Assert.NotNull(result.Payment!.PaymentUrl);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Create_SameIdWithOtherDeadline_IsRejectedAndTheDeadlineIsKept(int minutes)
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        await CreateAsync(paymentId, orderId);

        var reuse = await CreateAsync(
            paymentId,
            orderId,
            expiresAtUtc: _deadline.AddMinutes(minutes));

        Assert.Equal(PaymentCreationStatus.ParametersMismatch, reuse.Status);
        Assert.Equal(_deadline, Assert.Single(await GetPaymentsAsync(orderId)).ExpiresAtUtc);
    }

    [Fact]
    public async Task Create_RepeatedWithTheSameDeadline_NeverExtendsIt()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        await CreateAsync(paymentId, orderId);
        _clock.Advance(TimeSpan.FromMinutes(20));

        var repeat = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Existing, repeat.Status);
        Assert.Equal(_deadline, Assert.Single(await GetPaymentsAsync(orderId)).ExpiresAtUtc);
        Assert.Equal(1, _provider.Calls);
    }

    [Fact]
    public async Task Create_PendingPaymentAtDeadline_IsExpiredAndStaysPending()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        await CreateAsync(paymentId, orderId);
        _clock.SetUtcNow(_deadline);

        var repeat = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Expired, repeat.Status);
        Assert.Null(repeat.Payment);
        var stored = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(PaymentStatus.Pending, stored.Status);
        Assert.NotNull(stored.ProviderPaymentId);
        Assert.Equal(1, _provider.Calls);
        Assert.Equal(0, await CountOutboxMessagesAboutAsync(paymentId));
    }

    [Theory]
    [InlineData(PaymentStatus.Failed)]
    [InlineData(PaymentStatus.Succeeded)]
    public async Task Create_FinishedAttemptAfterDeadline_ReturnsItsStatus(PaymentStatus status)
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        await CreateAsync(paymentId, orderId);
        await SetStatusAsync(paymentId, status);
        _clock.SetUtcNow(_deadline.AddHours(1));

        var repeat = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Existing, repeat.Status);
        Assert.Equal(status, repeat.Payment!.Status);
        Assert.Equal(status, Assert.Single(await GetPaymentsAsync(orderId)).Status);
        Assert.Equal(1, _provider.Calls);
    }

    [Fact]
    public async Task Create_PendingWithoutSessionAfterDeadline_DoesNotCallTheProvider()
    {
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        _provider.FailNextCalls(1);
        await Assert.ThrowsAsync<HttpRequestException>(() => CreateAsync(paymentId, orderId));
        _clock.SetUtcNow(_deadline);

        var retry = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Expired, retry.Status);
        Assert.Equal(1, _provider.Calls);
        var stored = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(PaymentStatus.Pending, stored.Status);
        Assert.Null(stored.ProviderPaymentId);
    }

    [Fact]
    public async Task Create_ProviderReceivesRequestAfterDeadline_LeavesPaymentPendingWithoutSession()
    {
        // PaymentService checked the deadline in time, but the provider got
        // the request after it and created no session.
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        _provider.ReportExpired = true;

        var result = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Expired, result.Status);
        Assert.Null(result.Payment);
        var stored = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(PaymentStatus.Pending, stored.Status);
        Assert.Null(stored.ProviderPaymentId);
        Assert.Null(stored.PaymentUrl);
        Assert.Equal(0, await CountOutboxMessagesAboutAsync(paymentId));

        _clock.SetUtcNow(_deadline);
        var retry = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Expired, retry.Status);
        Assert.Equal(1, _provider.Calls);
        Assert.Equal(PaymentStatus.Pending, Assert.Single(await GetPaymentsAsync(orderId)).Status);
    }

    [Fact]
    public async Task Create_ProviderAnswersAfterDeadline_StoresTheSessionButReturnsNoUrl()
    {
        // The provider created the session in time, but its answer arrived
        // after the deadline: the session is kept for its webhook, the URL
        // is not handed out.
        var paymentId = Guid.NewGuid();
        var orderId = _nextOrderId++;
        _provider.BeforeAnswer = () => _clock.SetUtcNow(_deadline);

        var result = await CreateAsync(paymentId, orderId);

        Assert.Equal(PaymentCreationStatus.Expired, result.Status);
        var stored = Assert.Single(await GetPaymentsAsync(orderId));
        Assert.Equal(PaymentStatus.Pending, stored.Status);
        Assert.NotNull(stored.ProviderPaymentId);
    }
}
