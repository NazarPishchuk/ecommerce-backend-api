using ECommerce.PaymentService.Services;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ECommerce.PaymentService.Messaging;

/// <summary>
/// Consumes <c>refund.requested</c> commands one at a time. A final refund
/// is acknowledged; an unclear outcome is copied to the next retry queue and
/// the original is acknowledged only after the broker confirmed the copy; a
/// command that can never succeed is rejected to the DLQ. If the copy cannot
/// be published, the original is neither acknowledged nor rejected: the
/// session ends and the broker delivers it again after reconnecting.
/// </summary>
public sealed class RefundRequestsConsumer(
    IOptions<RabbitMqOptions> rabbitMqOptions,
    IOptions<RefundRequestsOptions> refundRequestsOptions,
    IServiceScopeFactory scopeFactory,
    ILogger<RefundRequestsConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    private readonly RabbitMqOptions _options = rabbitMqOptions.Value;

    private readonly IReadOnlyList<TimeSpan> _retryDelays = refundRequestsOptions.Value.RetryDelays;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            ClientProvidedName = "ecommerce-payment-refund-consumer",
            AutomaticRecoveryEnabled = false,
            ConsumerDispatchConcurrency = 1
        };

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ConsumeAsync(factory, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Refund command consumer connection failed.");
                }

                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ConsumeAsync(ConnectionFactory factory, CancellationToken stoppingToken)
    {
        await using var connection = await factory.CreateConnectionAsync(stoppingToken);

        // Confirms with tracking: a retry copy counts as published only when
        // the broker confirmed it, and an unroutable copy (mandatory) throws.
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true),
            stoppingToken);

        var sessionEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        channel.ChannelShutdownAsync += (_, _) =>
        {
            sessionEnded.TrySetResult(true);
            return Task.CompletedTask;
        };

        await RefundRequestQueueTopology.DeclareAsync(
            channel,
            _options.ExchangeName,
            _retryDelays,
            stoppingToken);

        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.UnregisteredAsync += (_, _) =>
        {
            sessionEnded.TrySetResult(true);
            return Task.CompletedTask;
        };

        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                await ProcessAsync(channel, delivery, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                sessionEnded.TrySetResult(true);
            }
            catch (Exception exception)
            {
                // Not acknowledged: closing the session returns the command
                // to the queue, so nothing is lost.
                logger.LogError(
                    exception,
                    "Refund command {MessageId} could not be settled; the consumer reconnects and it is delivered again.",
                    delivery.BasicProperties.MessageId);

                sessionEnded.TrySetResult(true);
            }
        };

        await channel.BasicConsumeAsync(
            queue: RefundRequestQueueTopology.QueueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken);

        logger.LogInformation(
            "Refund command consumer is listening on {QueueName}.",
            RefundRequestQueueTopology.QueueName);

        await sessionEnded.Task.WaitAsync(stoppingToken);
    }

    private async Task ProcessAsync(
        IChannel channel,
        BasicDeliverEventArgs delivery,
        CancellationToken stoppingToken)
    {
        var disposition = await HandleAsync(delivery, stoppingToken);

        if (disposition == RefundCommandDisposition.Ack)
        {
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);
            return;
        }

        if (disposition == RefundCommandDisposition.Retry)
        {
            var step = RefundRetryPolicy.Next(delivery.BasicProperties.Headers, _retryDelays);

            if (step is RefundRetryStep.Delay delay)
            {
                // Throws if the copy is not confirmed: the original stays unacknowledged.
                await PublishRetryAsync(channel, delivery, delay, stoppingToken);
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);

                logger.LogWarning(
                    "Refund command {MessageId} is retried ({RetryCount}) through {RetryQueue}.",
                    delivery.BasicProperties.MessageId,
                    delay.RetryCount,
                    delay.QueueName);

                return;
            }

            logger.LogError(
                "Refund command {MessageId} is dead-lettered: {Reason} The refund stays pending.",
                delivery.BasicProperties.MessageId,
                ((RefundRetryStep.DeadLetter)step).Reason);
        }

        await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, stoppingToken);
    }

    private async Task<RefundCommandDisposition> HandleAsync(
        BasicDeliverEventArgs delivery,
        CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();

            var handler = scope.ServiceProvider.GetRequiredService<RefundRequestedHandler>();

            return await handler.HandleAsync(
                delivery.BasicProperties.MessageId,
                delivery.BasicProperties.Type,
                delivery.Body,
                stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Refund command {MessageId} failed unexpectedly; it will be retried.",
                delivery.BasicProperties.MessageId);

            return RefundCommandDisposition.Retry;
        }
    }

    /// <summary>
    /// Copies the delivery (body, MessageId, Type, content headers, custom
    /// headers) to a retry queue through the default exchange, persistent
    /// and mandatory, and waits for the broker's confirmation.
    /// </summary>
    private static async Task PublishRetryAsync(
        IChannel channel,
        BasicDeliverEventArgs delivery,
        RefundRetryStep.Delay delay,
        CancellationToken cancellationToken)
    {
        var original = delivery.BasicProperties;

        // Broker-set x-* headers (x-death and similar) are not copied.
        var headers = (original.Headers ?? new Dictionary<string, object?>())
            .Where(header => !header.Key.StartsWith("x-", StringComparison.Ordinal))
            .ToDictionary(header => header.Key, header => header.Value);

        headers[RefundRetryPolicy.RetryCountHeader] = delay.RetryCount;

        var properties = new BasicProperties
        {
            MessageId = original.MessageId,
            Type = original.Type,
            ContentType = original.ContentType,
            ContentEncoding = original.ContentEncoding,
            CorrelationId = original.CorrelationId,
            Timestamp = original.Timestamp,
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers
        };

        await channel.BasicPublishAsync(
            exchange: string.Empty,
            routingKey: delay.QueueName,
            mandatory: true,
            basicProperties: properties,
            body: delivery.Body,
            cancellationToken: cancellationToken);
    }
}
