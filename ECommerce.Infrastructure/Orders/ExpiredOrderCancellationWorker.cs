using ECommerce.Application.Interfaces;
using ECommerce.Application.Orders;
using ECommerce.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ECommerce.Infrastructure.Orders;

/// <summary>Counts of one cancellation cycle.</summary>
public sealed record ExpiredOrderCancellationCycle(
    int Cancelled,
    int Skipped,
    int Failed);

/// <summary>
/// Cancels orders whose reservation has expired and returns their stock.
/// Every order is cancelled in its own DI scope and database transaction by
/// <see cref="IOrderService.CancelExpiredAsync"/>, whose conditional update
/// decides any race (manual cancel, payment start, payment events, other
/// instances of this worker).
/// </summary>
public sealed class ExpiredOrderCancellationWorker(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ExpiredOrderCancellationOptions options,
    ILogger<ExpiredOrderCancellationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CancelExpiredOrdersAsync(stoppingToken);

                await Task.Delay(
                    options.PollingInterval,
                    timeProvider,
                    stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Expired order cancellation cycle failed. Retrying in {PollingInterval}.",
                    options.PollingInterval);

                try
                {
                    await Task.Delay(
                        options.PollingInterval,
                        timeProvider,
                        stoppingToken);
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// One cycle: visits every order that is expired at the cycle's start,
    /// page by page in deadline order. The next page always starts after the
    /// last visited order, so orders that keep failing are retried in the
    /// next cycle but never block the orders behind them.
    /// </summary>
    public async Task<ExpiredOrderCancellationCycle> CancelExpiredOrdersAsync(
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cancelled = 0;
        var skipped = 0;
        var failed = 0;

        ExpiredOrderRef? cursor = null;
        IReadOnlyList<ExpiredOrderRef> page;

        do
        {
            page = await GetPageAsync(now, cursor, cancellationToken);

            foreach (var expired in page)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (await TryCancelAsync(expired, now, cancellationToken))
                        cancelled++;
                    else
                        skipped++;
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException ||
                    !cancellationToken.IsCancellationRequested)
                {
                    failed++;

                    logger.LogError(
                        exception,
                        "Could not cancel expired order {OrderId} (reservation expired at {ReservationExpiresAtUtc}). " +
                        "It is retried in the next cycle.",
                        expired.OrderId,
                        expired.ReservationExpiresAtUtc);
                }

                cursor = expired;
            }
        }
        while (page.Count == options.BatchSize);

        if (cancelled > 0 || failed > 0)
        {
            logger.LogInformation(
                "Expired order cancellation cycle: {Cancelled} cancelled, {Skipped} skipped, {Failed} failed.",
                cancelled,
                skipped,
                failed);
        }

        return new ExpiredOrderCancellationCycle(cancelled, skipped, failed);
    }

    private async Task<IReadOnlyList<ExpiredOrderRef>> GetPageAsync(
        DateTimeOffset now,
        ExpiredOrderRef? cursor,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<IOrderService>()
            .GetExpiredOrdersPageAsync(
                now,
                cursor,
                options.BatchSize,
                cancellationToken);
    }

    private async Task<bool> TryCancelAsync(
        ExpiredOrderRef expired,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();

        var result = await scope.ServiceProvider
            .GetRequiredService<IOrderService>()
            .CancelExpiredAsync(
                expired.OrderId,
                now,
                cancellationToken);

        if (result.IsFailure)
        {
            // Paid, cancelled or started paying in the meantime.
            logger.LogDebug(
                "Expired order {OrderId} was not cancelled: {ErrorCode}.",
                expired.OrderId,
                result.Error!.Code);

            return false;
        }

        var order = result.Value!;

        if (order.PaymentStatus == OrderPaymentStatus.PaymentPending)
        {
            logger.LogWarning(
                "Cancelled expired order {OrderId} (reservation expired at {ReservationExpiresAtUtc}) " +
                "while payment attempt {PaymentAttemptId} was still in progress. " +
                "A late successful payment will need a refund.",
                order.OrderId,
                order.ReservationExpiresAtUtc,
                order.PaymentAttemptId);
        }
        else
        {
            logger.LogInformation(
                "Cancelled expired order {OrderId} (reservation expired at {ReservationExpiresAtUtc}, " +
                "payment status {PaymentStatus}).",
                order.OrderId,
                order.ReservationExpiresAtUtc,
                order.PaymentStatus);
        }

        return true;
    }
}
