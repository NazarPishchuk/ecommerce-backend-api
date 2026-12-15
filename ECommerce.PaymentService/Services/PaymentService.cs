using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.PaymentService.Services;

public class PaymentService(
        PaymentDbContext dbContext,
        IPaymentProvider paymentProvider) : IPaymentService
{
    private const int SqlPrimaryKeyViolation = 2627;
    private const int SqlUniqueIndexViolation = 2601;

    /// <summary>
    /// Creates the payment attempt <paramref name="paymentId"/> or returns its
    /// current state. Repeated and concurrent calls with the same id are
    /// idempotent; a payment with another id is never returned. No database
    /// transaction is held while the payment provider is called.
    /// </summary>
    public async Task<PaymentCreationResult> CreatePaymentAsync(
        Guid paymentId,
        int orderId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        var normalizedCurrency = currency.ToUpperInvariant();

        var payment = await FindAsync(paymentId, cancellationToken);
        var created = false;

        if (payment is null)
        {
            var newPayment = new Payment
            {
                Id = paymentId,
                OrderId = orderId,
                Amount = amount,
                Currency = normalizedCurrency,
                Status = PaymentStatus.Pending,
                CreatedAt = DateTime.UtcNow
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
            !string.Equals(
                payment.Currency,
                normalizedCurrency,
                StringComparison.Ordinal))
        {
            return new PaymentCreationResult(
                PaymentCreationStatus.ParametersMismatch,
                null);
        }

        if (payment.Status == PaymentStatus.Pending &&
            payment.ProviderPaymentId is null)
        {
            payment = await AttachProviderSessionAsync(
                payment,
                cancellationToken);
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
    /// </summary>
    private async Task<Payment> AttachProviderSessionAsync(
        Payment payment,
        CancellationToken cancellationToken)
    {
        var providerResult = await paymentProvider.CreatePaymentAsync(
            payment.Id,
            payment.Amount,
            payment.Currency,
            cancellationToken);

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
