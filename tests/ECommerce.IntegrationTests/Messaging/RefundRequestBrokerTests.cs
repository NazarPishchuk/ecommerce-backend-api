using System.Text;
using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Messaging;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using ECommerce.PaymentService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Topology = ECommerce.PaymentService.Messaging.RefundRequestQueueTopology;

namespace ECommerce.IntegrationTests.Messaging;

/// <summary>
/// PaymentService's <c>refund.requested</c> consumer against a real
/// RabbitMQ broker and a real SQL Server: topology, retries through the TTL
/// queues, exhaustion to the DLQ, a retry copy that cannot be published,
/// and redelivery of a command that was already handled. Each test starts
/// from deleted refund queues and its own consumer.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundRequestBrokerTests(SqlServerFixture sqlServer, RabbitMqFixture rabbitMq)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly RefundTestDatabase _db = new(sqlServer.CreateConnectionString(nameof(RefundRequestBrokerTests)));
    private readonly FakeProvider _provider = new();
    private ServiceProvider _services = null!;
    private RefundRequestsConsumer? _consumer;
    private int[] _delays = [1, 2, 3];

    public async Task InitializeAsync()
    {
        await _db.MigrateAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _db.CreateDbContext());
        services.AddSingleton<IPaymentProvider>(_provider);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IRefundService, RefundService>();
        services.AddScoped<RefundRequestedHandler>();
        services.AddSingleton<IOptions<RefundRequestsOptions>>(_ =>
            Options.Create(new RefundRequestsOptions { RetryDelaysSeconds = _delays }));
        _services = services.BuildServiceProvider(validateScopes: true);

        await rabbitMq.DeleteQueuesAsync(AllQueues([1, 2, 3, 4, 5, 6]));
    }

    public async Task DisposeAsync()
    {
        if (_consumer is not null)
        {
            await _consumer.StopAsync(CancellationToken.None);
            _consumer.Dispose();
        }

        await _services.DisposeAsync();
    }

    private static string[] AllQueues(int[] delays) =>
        [Topology.QueueName, Topology.DeadLetterQueueName,
         .. delays.Distinct().Select(seconds => Topology.RetryQueueName(TimeSpan.FromSeconds(seconds)))];

    private async Task StartConsumerAsync(params int[] delays)
    {
        if (delays.Length > 0)
            _delays = delays;

        var options = new RefundRequestsOptions { RetryDelaysSeconds = _delays };

        _consumer = new RefundRequestsConsumer(
            Options.Create(new RabbitMqOptions
            {
                HostName = rabbitMq.HostName,
                Port = rabbitMq.Port,
                UserName = RabbitMqFixture.UserName,
                Password = RabbitMqFixture.Password,
                ExchangeName = RabbitMqFixture.ExchangeName
            }),
            Options.Create(options),
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<RefundRequestsConsumer>.Instance);

        await _consumer.StartAsync(CancellationToken.None);

        // Listening once every queue of the topology exists.
        await Eventually.WaitAsync(async () =>
        {
            foreach (var queue in AllQueues(_delays))
            {
                if (await rabbitMq.CountReadyAsync(queue) is null)
                    return false;
            }

            return true;
        }, Timeout, "The consumer did not declare its topology.");
    }

    private static RefundRequested Command(Payment payment, Guid refundId, decimal amount) =>
        new(Guid.NewGuid(), refundId, payment.Id, payment.OrderId, amount, "EUR", DateTime.UtcNow);

    private Task PublishAsync(RefundRequested command, string type = nameof(RefundRequested)) =>
        rabbitMq.PublishAsync(
            RabbitMqFixture.ExchangeName,
            MessageRoutingKeys.RefundRequested,
            command.MessageId.ToString(),
            type,
            JsonSerializer.SerializeToUtf8Bytes(command));

    private async Task<Refund> WaitForFinalRefundAsync(Guid refundId)
    {
        Refund? refund = null;

        await Eventually.WaitAsync(async () =>
        {
            refund = await _db.ReadRefundAsync(refundId);
            return refund is { Status: not RefundStatus.Pending };
        }, Timeout, $"Refund {refundId} did not become final.");

        return refund!;
    }

    private Task WaitUntilDrainedAsync() =>
        Eventually.WaitAsync(
            async () => await rabbitMq.CountReadyAsync(Topology.QueueName) == 0,
            Timeout,
            "The main queue was not drained.");

    private static void AssertArguments(System.Text.Json.JsonElement queue, IDictionary<string, object?> expected)
    {
        var arguments = queue.GetProperty("arguments");

        Assert.Equal(
            expected.Keys.Order(),
            arguments.EnumerateObject().Select(argument => argument.Name).Order());

        foreach (var (name, value) in expected)
        {
            var actual = arguments.GetProperty(name);
            Assert.Equal(
                value is long or int ? Convert.ToInt64(value).ToString() : value!.ToString(),
                actual.ValueKind == JsonValueKind.Number ? actual.GetInt64().ToString() : actual.GetString());
        }

        Assert.True(queue.GetProperty("durable").GetBoolean());
        Assert.False(queue.GetProperty("auto_delete").GetBoolean());
        Assert.Equal("quorum", queue.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Topology_DeclaresEachQueueForItsResponsibility()
    {
        await StartConsumerAsync(1, 2, 3);

        // Main queue: reliable dead-lettering to the DLQ.
        AssertArguments((await rabbitMq.GetQueueAsync(Topology.QueueName))!.Value, new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = Topology.DeadLetterExchangeName,
            ["x-dead-letter-routing-key"] = Topology.DeadLetterRoutingKey,
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = "reject-publish"
        });

        Assert.Equal(
            [(RabbitMqFixture.ExchangeName, MessageRoutingKeys.RefundRequested),
             (Topology.RequeueExchangeName, MessageRoutingKeys.RefundRequested)],
            (await rabbitMq.GetQueueBindingsAsync(Topology.QueueName)).Order());

        // Retry queues: TTL, then back to the main queue with the command's routing key.
        foreach (var seconds in new[] { 1, 2, 3 })
        {
            var name = Topology.RetryQueueName(TimeSpan.FromSeconds(seconds));
            Assert.Equal($"payments.refund-requests.retry.{seconds}s", name);

            AssertArguments((await rabbitMq.GetQueueAsync(name))!.Value, new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-message-ttl"] = seconds * 1000L,
                ["x-dead-letter-exchange"] = Topology.RequeueExchangeName,
                ["x-dead-letter-routing-key"] = MessageRoutingKeys.RefundRequested,
                ["x-dead-letter-strategy"] = "at-least-once",
                ["x-overflow"] = "reject-publish"
            });

            Assert.Empty(await rabbitMq.GetQueueBindingsAsync(name));
        }

        // Only the main queue receives from the requeue exchange.
        Assert.Equal(
            [(Topology.QueueName, MessageRoutingKeys.RefundRequested)],
            await rabbitMq.GetExchangeBindingsAsync(Topology.RequeueExchangeName));

        // DLQ: durable quorum queue, no expiry, no limit, no further dead-lettering.
        AssertArguments((await rabbitMq.GetQueueAsync(Topology.DeadLetterQueueName))!.Value, new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum"
        });

        Assert.Equal(
            [(Topology.DeadLetterExchangeName, Topology.DeadLetterRoutingKey)],
            await rabbitMq.GetQueueBindingsAsync(Topology.DeadLetterQueueName));
    }

    [Fact]
    public async Task Command_IsRefunded_Announced_AndAcknowledged()
    {
        await StartConsumerAsync();
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);

        await PublishAsync(command);

        Assert.Equal(RefundStatus.Succeeded, (await WaitForFinalRefundAsync(command.RefundId)).Status);
        await WaitUntilDrainedAsync();
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, command.RefundId);
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(Topology.DeadLetterQueueName));
    }

    [Fact]
    public async Task UnknownOutcome_IsRetriedThroughTheTtlQueue_WithTheSameIdentity()
    {
        await StartConsumerAsync(4, 5, 6);
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);
        _provider.FailNextRefund(new HttpRequestException("Connection reset."));
        var retryQueue = Topology.RetryQueueName(TimeSpan.FromSeconds(4));

        await PublishAsync(command);

        // The copy waits in the first retry queue, with the original identity.
        await Eventually.WaitAsync(async () => await rabbitMq.CountReadyAsync(retryQueue) == 1, Timeout);
        var copy = await rabbitMq.PeekAsync(retryQueue);
        Assert.NotNull(copy);
        Assert.Equal(command.MessageId.ToString(), copy.BasicProperties.MessageId);
        Assert.Equal(nameof(RefundRequested), copy.BasicProperties.Type);
        Assert.Equal(DeliveryModes.Persistent, copy.BasicProperties.DeliveryMode);
        Assert.Equal(1, Convert.ToInt32(copy.BasicProperties.Headers![RefundRetryPolicy.RetryCountHeader]));
        Assert.Equal(command, JsonSerializer.Deserialize<RefundRequested>(copy.Body.Span));
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(command.RefundId))!.Status);
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(Topology.QueueName));

        // After the TTL it returns with routing key refund.requested, passes validation and completes.
        Assert.Equal(RefundStatus.Succeeded, (await WaitForFinalRefundAsync(command.RefundId)).Status);
        await WaitUntilDrainedAsync();

        Assert.Equal(2, _provider.RefundCalls);
        Assert.All(_provider.RefundRequests, request => Assert.Equal(command.RefundId, request.RefundId));
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, command.RefundId);
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(Topology.DeadLetterQueueName));
    }

    [Fact]
    public async Task PersistentlyUnknownOutcome_EndsInTheDlq_AndTheRefundStaysPending()
    {
        await StartConsumerAsync(1, 2, 3);
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);
        _provider.BeforeRefund = _ => throw new HttpRequestException("Provider unavailable.");

        await PublishAsync(command);

        await Eventually.WaitAsync(
            async () => await rabbitMq.CountReadyAsync(Topology.DeadLetterQueueName) == 1,
            Timeout,
            "The command did not reach the DLQ.");

        // One attempt plus three retries.
        Assert.Equal(4, _provider.RefundCalls);
        Assert.Equal(RefundStatus.Pending, (await _db.ReadRefundAsync(command.RefundId))!.Status);
        Assert.Equal(40m, await _db.ReservedAsync(payment.Id));
        Assert.Empty(await _db.ReadOutcomeEventsAsync(command.RefundId));

        var dead = await rabbitMq.PeekAsync(Topology.DeadLetterQueueName);
        Assert.Equal(command.MessageId.ToString(), dead!.BasicProperties.MessageId);
        Assert.Equal(nameof(RefundRequested), dead.BasicProperties.Type);
        Assert.Equal(3, Convert.ToInt32(dead.BasicProperties.Headers![RefundRetryPolicy.RetryCountHeader]));
    }

    [Fact]
    public async Task RetryCopyThatCannotBePublished_LeavesTheOriginalUnacknowledged_AndItIsRedelivered()
    {
        await StartConsumerAsync(1, 2, 3);
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);

        // The copy is unroutable: the mandatory publish is returned and throws.
        await rabbitMq.DeleteQueuesAsync(Topology.RetryQueueName(TimeSpan.FromSeconds(1)));
        _provider.FailNextRefund(new HttpRequestException("Connection reset."));

        await PublishAsync(command);

        // The session ends, the consumer reconnects (redeclaring the retry
        // queue) and the broker delivers the unacknowledged original again.
        Assert.Equal(RefundStatus.Succeeded, (await WaitForFinalRefundAsync(command.RefundId)).Status);
        await WaitUntilDrainedAsync();

        Assert.Equal(2, _provider.RefundCalls);
        Assert.Equal(1, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, command.RefundId);
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(Topology.DeadLetterQueueName));
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(Topology.RetryQueueName(TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task RedeliveredHandledCommand_IsAcknowledged_WithoutTheProviderOrASecondEvent()
    {
        // As after a crash between commit and ack: the same message arrives again.
        await StartConsumerAsync();
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);

        await PublishAsync(command);
        await WaitForFinalRefundAsync(command.RefundId);
        await WaitUntilDrainedAsync();
        var calls = _provider.RefundCalls;

        await PublishAsync(command);
        await PublishAsync(command with { MessageId = Guid.NewGuid() });

        // One message at a time, in order: once a later command is final,
        // both redeliveries have been handled.
        var sentinel = Command(payment, Guid.NewGuid(), 10m);
        await PublishAsync(sentinel);
        await WaitForFinalRefundAsync(sentinel.RefundId);

        Assert.Equal(calls + 1, _provider.RefundCalls);
        Assert.Equal(2, _provider.FinancialEffects);
        await RefundAssert.SingleSucceededEventAsync(_db, command.RefundId);
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(Topology.DeadLetterQueueName));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("message-id")]
    [InlineData("body")]
    public async Task InvalidCommand_IsDeadLettered_WithoutTouchingThePayment(string defect)
    {
        await StartConsumerAsync();
        var payment = await _db.SeedPaymentAsync();
        var command = Command(payment, Guid.NewGuid(), 40m);

        await rabbitMq.PublishAsync(
            RabbitMqFixture.ExchangeName,
            MessageRoutingKeys.RefundRequested,
            defect == "message-id" ? Guid.NewGuid().ToString() : command.MessageId.ToString(),
            defect == "type" ? nameof(RefundSucceeded) : nameof(RefundRequested),
            defect == "body" ? Encoding.UTF8.GetBytes("{not json") : JsonSerializer.SerializeToUtf8Bytes(command));

        await Eventually.WaitAsync(
            async () => await rabbitMq.CountReadyAsync(Topology.DeadLetterQueueName) == 1,
            Timeout);

        Assert.Empty(await _db.ReadRefundsAsync(payment.Id));
        Assert.Equal(0, _provider.RefundCalls);
    }
}
