using ECommerce.Infrastructure.Messaging;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ECommerce.Infrastructure.HealthChecks;

/// <summary>
/// Checks that the broker accepts this application's connection. Keeps one
/// connection of its own (register as a singleton): the publisher connects
/// lazily, so its state says nothing about the broker.
/// </summary>
public sealed class RabbitMqHealthCheck(
    IOptions<RabbitMqOptions> options,
    TimeProvider timeProvider) : IHealthCheck, IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly ConnectionFactory _connectionFactory = new()
    {
        HostName = options.Value.HostName,
        Port = options.Value.Port,
        UserName = options.Value.UserName,
        Password = options.Value.Password,
        ClientProvidedName = "ecommerce-api-health",
        AutomaticRecoveryEnabled = false,
        // Bounds how long a silently lost connection still looks open.
        RequestedHeartbeat = TimeSpan.FromSeconds(10)
    };

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private volatile IConnection? _connection;
    private DateTimeOffset _nextAttemptAt = DateTimeOffset.MinValue;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_connection is { IsOpen: true })
            return HealthCheckResult.Healthy();

        await _connectLock.WaitAsync(cancellationToken);

        try
        {
            // Another request may have connected while this one was waiting.
            if (_connection is { IsOpen: true })
                return HealthCheckResult.Healthy();

            // The endpoint is anonymous: requests must not turn into a stream
            // of connection attempts while the broker is down.
            if (timeProvider.GetUtcNow() < _nextAttemptAt)
                return new HealthCheckResult(context.Registration.FailureStatus);

            return await ConnectAsync(context, cancellationToken);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is { } connection)
            await connection.DisposeAsync();
    }

    private async Task<HealthCheckResult> ConnectAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);

        try
        {
            if (_connection is { } closedConnection)
            {
                _connection = null;
                await closedConnection.DisposeAsync();
            }

            _connection = await _connectionFactory.CreateConnectionAsync(timeout.Token);

            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _nextAttemptAt = timeProvider.GetUtcNow() + RetryDelay;

            return new HealthCheckResult(
                context.Registration.FailureStatus,
                exception: exception);
        }
    }
}
