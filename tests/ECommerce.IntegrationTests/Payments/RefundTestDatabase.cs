using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Persistence.Outbox;
using ECommerce.PaymentService.Providers;
using ECommerce.PaymentService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// A PaymentService database for refund tests. Every operation gets its own
/// <see cref="PaymentDbContext"/> (and therefore its own connection), with
/// <see cref="Gate"/> attached to observe and control its SQL commands.
/// </summary>
public sealed class RefundTestDatabase(string connectionString)
{
    private int _nextOrderId;

    public string ConnectionString { get; } = connectionString;

    public SqlCommandGate Gate { get; } = new();

    public PaymentDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<PaymentDbContext>()
            .UseSqlServer(ConnectionString)
            .AddInterceptors(Gate)
            .Options);

    public async Task MigrateAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    /// <summary>Runs one refund operation on its own context and connection.</summary>
    public async Task<T> UseServiceAsync<T>(
        IPaymentProvider provider,
        TimeProvider clock,
        Func<RefundService, Task<T>> action)
    {
        await using var db = CreateDbContext();
        var service = new RefundService(db, provider, clock, NullLogger<RefundService>.Instance);

        return await action(service);
    }

    public async Task<Payment> SeedPaymentAsync(
        decimal amount = 100m,
        string currency = "EUR",
        PaymentStatus status = PaymentStatus.Succeeded,
        DateTimeOffset? expiresAtUtc = null)
    {
        var now = DateTimeOffset.UtcNow;

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            OrderId = Interlocked.Increment(ref _nextOrderId),
            Amount = amount,
            Currency = currency,
            Status = status,
            ProviderPaymentId = $"fake_{Guid.NewGuid():N}",
            PaymentUrl = "https://provider.test/pay/1",
            CreatedAt = now.UtcDateTime,
            PaidAt = status == PaymentStatus.Succeeded ? now.UtcDateTime : null,
            ExpiresAtUtc = expiresAtUtc ?? now.AddMinutes(30)
        };

        await using var db = CreateDbContext();
        db.Payments.Add(payment);
        await db.SaveChangesAsync();

        return payment;
    }

    public async Task<Payment> ReadPaymentAsync(Guid paymentId)
    {
        await using var db = CreateDbContext();

        return await db.Payments.AsNoTracking().SingleAsync(payment => payment.Id == paymentId);
    }

    public async Task<Refund?> ReadRefundAsync(Guid refundId)
    {
        await using var db = CreateDbContext();

        return await db.Refunds.AsNoTracking().SingleOrDefaultAsync(refund => refund.Id == refundId);
    }

    public async Task<List<Refund>> ReadRefundsAsync(Guid paymentId)
    {
        await using var db = CreateDbContext();

        return await db.Refunds.AsNoTracking()
            .Where(refund => refund.PaymentId == paymentId)
            .OrderBy(refund => refund.CreatedAtUtc)
            .ToListAsync();
    }

    /// <summary>
    /// The <c>RefundSucceeded</c>/<c>RefundFailed</c> outbox messages of one
    /// refund, in insertion order. Exactly one must exist once it is final.
    /// </summary>
    public async Task<List<RefundOutcomeEvent>> ReadOutcomeEventsAsync(Guid refundId)
    {
        await using var db = CreateDbContext();

        var messages = await db.OutboxMessages.AsNoTracking()
            .Where(message =>
                message.Type == nameof(RefundSucceeded) ||
                message.Type == nameof(RefundFailed))
            .OrderBy(message => message.OccurredAtUtc)
            .ToListAsync();

        return messages
            .Select(RefundOutcomeEvent.From)
            .Where(outcome => outcome.RefundId == refundId)
            .ToList();
    }

    /// <summary>Sum of pending and succeeded refunds: the amount no longer refundable.</summary>
    public async Task<decimal> ReservedAsync(Guid paymentId)
    {
        var refunds = await ReadRefundsAsync(paymentId);

        return refunds
            .Where(refund => refund.Status is RefundStatus.Pending or RefundStatus.Succeeded)
            .Sum(refund => refund.Amount);
    }
}

/// <summary>A refund outcome outbox message with its deserialized payload.</summary>
public sealed record RefundOutcomeEvent(
    OutboxMessage Message,
    RefundSucceeded? Succeeded,
    RefundFailed? Failed)
{
    public Guid RefundId => Succeeded?.RefundId ?? Failed!.RefundId;

    public Guid PayloadMessageId => Succeeded?.MessageId ?? Failed!.MessageId;

    public static RefundOutcomeEvent From(OutboxMessage message) =>
        message.Type == nameof(RefundSucceeded)
            ? new(message, JsonSerializer.Deserialize<RefundSucceeded>(message.Payload)!, null)
            : new(message, null, JsonSerializer.Deserialize<RefundFailed>(message.Payload)!);
}
