using ECommerce.Contracts.Messaging;
using RabbitMQ.Client;

namespace ECommerce.PaymentService.Messaging;

/// <summary>
/// Queues of the <c>refund.requested</c> command. Every queue is a durable
/// quorum queue; each is declared for its own responsibility:
/// <list type="bullet">
/// <item>The main queue dead-letters rejected commands to the DLQ
/// (at-least-once, so a dead-lettered command is never dropped).</item>
/// <item>Each retry queue holds a copy for its TTL, then dead-letters it
/// (at-least-once) through the requeue exchange back to the main queue with
/// the routing key <c>refund.requested</c>. Only the main queue is bound to
/// that exchange, so other consumers of the command never see a retry.</item>
/// <item>The DLQ keeps commands until an operator handles them: no TTL, no
/// length limit and no further dead-lettering.</item>
/// </list>
/// <c>x-overflow=reject-publish</c> is required by at-least-once
/// dead-lettering; without a length limit it never rejects anything.
/// </summary>
public static class RefundRequestQueueTopology
{
    public const string QueueName = "payments.refund-requests";

    public const string RequeueExchangeName = "payments.refund-requests.requeue";

    public const string DeadLetterExchangeName = "payments.refund-requests.dead-letter";

    public const string DeadLetterRoutingKey = "payments.refund-requests.rejected";

    public const string DeadLetterQueueName = "payments.refund-requests.dlq";

    public static string RetryQueueName(TimeSpan delay) =>
        $"{QueueName}.retry.{(long)delay.TotalSeconds}s";

    public static async Task DeclareAsync(
        IChannel channel,
        string exchangeName,
        IReadOnlyList<TimeSpan> retryDelays,
        CancellationToken cancellationToken)
    {
        await DeclareExchangeAsync(channel, exchangeName, cancellationToken);
        await DeclareExchangeAsync(channel, RequeueExchangeName, cancellationToken);
        await DeclareExchangeAsync(channel, DeadLetterExchangeName, cancellationToken);

        await channel.QueueDeclareAsync(
            queue: DeadLetterQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: DeadLetterQueueArguments(),
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: DeadLetterQueueName,
            exchange: DeadLetterExchangeName,
            routingKey: DeadLetterRoutingKey,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: QueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: MainQueueArguments(),
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: QueueName,
            exchange: exchangeName,
            routingKey: MessageRoutingKeys.RefundRequested,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: QueueName,
            exchange: RequeueExchangeName,
            routingKey: MessageRoutingKeys.RefundRequested,
            cancellationToken: cancellationToken);

        foreach (var delay in retryDelays)
        {
            // Retry copies are published to the default exchange with the
            // queue name as routing key: no binding is needed.
            await channel.QueueDeclareAsync(
                queue: RetryQueueName(delay),
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: RetryQueueArguments(delay),
                cancellationToken: cancellationToken);
        }
    }

    public static Dictionary<string, object?> MainQueueArguments() => new()
    {
        ["x-queue-type"] = "quorum",
        ["x-dead-letter-exchange"] = DeadLetterExchangeName,
        ["x-dead-letter-routing-key"] = DeadLetterRoutingKey,
        ["x-dead-letter-strategy"] = "at-least-once",
        ["x-overflow"] = "reject-publish"
    };

    public static Dictionary<string, object?> RetryQueueArguments(TimeSpan delay) => new()
    {
        ["x-queue-type"] = "quorum",
        ["x-message-ttl"] = (long)delay.TotalMilliseconds,
        ["x-dead-letter-exchange"] = RequeueExchangeName,
        ["x-dead-letter-routing-key"] = MessageRoutingKeys.RefundRequested,
        ["x-dead-letter-strategy"] = "at-least-once",
        ["x-overflow"] = "reject-publish"
    };

    public static Dictionary<string, object?> DeadLetterQueueArguments() => new()
    {
        ["x-queue-type"] = "quorum"
    };

    private static Task DeclareExchangeAsync(
        IChannel channel,
        string exchangeName,
        CancellationToken cancellationToken) =>
        channel.ExchangeDeclareAsync(
            exchange: exchangeName,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);
}
