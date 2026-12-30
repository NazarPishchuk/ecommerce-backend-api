using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ECommerce.PaymentService.Services;

public class PaymentService(
        PaymentDbContext dbContext,
        IPaymentProvider paymentProvider,
        TimeProvider timeProvider,
        IOptions<StorefrontOptions> storefrontOptions) : IPaymentService
{
    private const int SqlPrimaryKeyViolation = 2627;
    private const int SqlUniqueIndexViolation = 2601;

    /// <summary>
    /// Creates the payment attempt <paramref name="paymentId"/> or returns its
    /// current state. Repeated and concurrent calls with the same id are
    /// idempotent; a payment with another id is never returned. No database
    /// transaction is held while the payment provider is called.
    /// <para>
    /// <paramref name="expiresAtUtc"/> is part of the request identity and is
    /// never extended. After it no new session is created and no URL is
    /// returned, but the stored status is never changed because of it: the
    /// provider may have accepted the payment before the deadline and only
    /// the provider's webhook decides the outcome.
    /// </para>
    /// </summary>
    public async Task<PaymentCreationResult> CreatePaymentAsync(
        Guid paymentId,
        int orderId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        var normalizedCurrency = currency.ToUpperInvariant();
        var deadline = expiresAtUtc.ToUniversalTime();

        var payment = await FindAsync(paymentId, cancellationToken);
        var created = false;

        if (payment is null)
        {
            var now = timeProvider.GetUtcNow();

            if (deadline <= now)
                return ExpiredResult;

            var newPayment = new Payment
            {
                Id = paymentId,
                OrderId = orderId,
                Amount = amount,
                Currency = normalizedCurrency,
                ExpiresAtUtc = deadline,
                Status = PaymentStatus.Pending,
                CreatedAt = now.UtcDateTime
            };

            dbContext.Payments.Add(newPayment);

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                created = true;
            }
            catch (DbUpdateException exception) when (
                exception.InnerException is SqlException
                {
                    Number: SqlPrimaryKeyViolation or SqlUniqueIndexViolation
                })
            {
                dbContext.ChangeTracker.Clear();
            }

            // Re-read in both cases: after a duplicate key the row was
            // inserted by a concurrent request with the same id, or another
            // payment of the order is active.
            payment = await FindAsync(paymentId, cancellationToken);

            if (payment is null)
            {
                return new PaymentCreationResult(
                    PaymentCreationStatus.OrderHasAnotherActivePayment,
                    null);
            }
        }

        if (payment.OrderId != orderId ||
            payment.Amount != amount ||
            payment.ExpiresAtUtc != deadline ||
            !string.Equals(
                payment.Currency,
                normalizedCurrency,
                StringComparison.Ordinal))
        {
            return new PaymentCreationResult(
                PaymentCreationStatus.ParametersMismatch,
                null);
        }

        // Succeeded and Failed are returned as they are, also after the
        // deadline. A pending payment past the deadline gets no URL and no
        // new session, and stays pending until the provider reports.
        if (payment.Status == PaymentStatus.Pending)
        {
            if (payment.ExpiresAtUtc <= timeProvider.GetUtcNow())
                return ExpiredResult;

            if (payment.ProviderPaymentId is null)
            {
                var attached = await AttachProviderSessionAsync(
                    payment,
                    cancellationToken);

                if (attached is null)
                    return ExpiredResult;

                payment = attached;

                // The provider may have answered after the deadline. The
                // session is stored (its webhook will match), but its URL
                // is no longer handed out.
                if (payment.ExpiresAtUtc <= timeProvider.GetUtcNow())
                    return ExpiredResult;
            }
        }

        return new PaymentCreationResult(
            created
                ? PaymentCreationStatus.Created
                : PaymentCreationStatus.Existing,
            ToResultDto(payment));
    }

    public async Task<GetPaymentDto?> GetPaymentAsync(
        Guid paymentId,
        CancellationToken cancellationToken = default)
    {
        return await dbContext.Payments
            .AsNoTracking()
            .Where(p => p.Id == paymentId)
            .Select(p => new GetPaymentDto(
                p.Id,
                p.OrderId,
                p.Amount,
                p.Currency,
                p.Status,
                p.CreatedAt,
                p.PaidAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Creates (or recovers) the provider session for a pending payment.
    /// The provider is idempotent by payment id, so a retry after a failure
    /// returns the same session. Only the first writer stores it.
    /// Returns null when the provider received the request after the
    /// deadline and created no session; the payment is left unchanged
    /// (pending, without a session), because no terminal outcome is known.
    /// </summary>
    private async Task<Payment?> AttachProviderSessionAsync(
        Payment payment,
        CancellationToken cancellationToken)
    {
        var result = await paymentProvider.CreatePaymentAsync(
            payment.Id,
            payment.Amount,
            payment.Currency,
            payment.ExpiresAtUtc,
            storefrontOptions.Value.GetOrderUrl(payment.OrderId),
            cancellationToken);

        if (result is not PaymentProviderResult.SessionCreated providerResult)
            return null;

        await dbContext.Payments
            .Where(p =>
                p.Id == payment.Id &&
                p.ProviderPaymentId == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        p => p.ProviderPaymentId,
                        providerResult.ProviderPaymentId)
                    .SetProperty(
                        p => p.PaymentUrl,
                        providerResult.PaymentUrl),
                cancellationToken);

        var stored = await FindAsync(payment.Id, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Payment '{payment.Id}' disappeared while attaching the provider session.");

        if (stored.ProviderPaymentId != providerResult.ProviderPaymentId)
        {
            throw new InvalidOperationException(
                $"Payment provider returned a different session for payment '{payment.Id}'.");
        }

        return stored;
    }

    private static readonly PaymentCreationResult ExpiredResult =
        new(PaymentCreationStatus.Expired, null);

    private Task<Payment?> FindAsync(
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        return dbContext.Payments
            .AsNoTracking()
            .SingleOrDefaultAsync(
                payment => payment.Id == paymentId,
                cancellationToken);
    }

    private static CreatePaymentResultDto ToResultDto(Payment payment)
    {
        return new CreatePaymentResultDto(
            payment.Id,
            payment.Status,
            payment.Status == PaymentStatus.Pending
                ? payment.PaymentUrl
                : null);
    }
}
