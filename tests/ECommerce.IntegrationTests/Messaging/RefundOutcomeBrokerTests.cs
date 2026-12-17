using System.Text;
using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Outbox;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace ECommerce.IntegrationTests.Messaging;

/// <summary>
/// The API side of refund messaging on a real RabbitMQ broker: the outcome
/// queue keeps its declaration and gains the refund bindings, a duplicated
/// outcome is applied once through the real consumer, and the outbox
/// publisher sends the message type and never loses an unroutable command.
/// No PaymentService runs here, so nothing is bound to <c>refund.requested</c>.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class RefundOutcomeBrokerTests(SqlServerFixture sqlServer, RabbitMqFixture rabbitMq)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private ApiTestHost _host = null!;

    public async Task InitializeAsync() =>
        _host = await ApiTestHost.CreateAsync(sqlServer.CreateConnectionString(nameof(RefundOutcomeBrokerTests)));

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private IOptions<RabbitMqOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new RabbitMqOptions
        {
            HostName = rabbitMq.HostName,
            Port = rabbitMq.Port,
            UserName = RabbitMqFixture.UserName,
            Password = RabbitMqFixture.Password,
            ExchangeName = RabbitMqFixture.ExchangeName
        });

    private async Task<PaymentEventsConsumer> StartConsumerAsync()
    {
        var consumer = new PaymentEventsConsumer(Options(), _host.ScopeFactory, NullLogger<PaymentEventsConsumer>.Instance);
        await consumer.StartAsync(CancellationToken.None);

        await Eventually.WaitAsync(
            async () => await rabbitMq.CountReadyAsync(PaymentQueueTopology.QueueName) is not null,
            Timeout);

        return consumer;
    }

    [Fact]
    public async Task OutcomeQueue_KeepsItsDeclaration_AndReceivesRefundOutcomes()
    {
        var consumer = await StartConsumerAsync();

        try
        {
            var queue = (await rabbitMq.GetQueueAsync(PaymentQueueTopology.QueueName))!.Value;
            var arguments = queue.GetProperty("arguments");

            Assert.Equal("quorum", queue.GetProperty("type").GetString());
            Assert.True(queue.GetProperty("durable").GetBoolean());
            Assert.Equal(
                ["x-dead-letter-exchange", "x-dead-letter-routing-key", "x-dead-letter-strategy", "x-overflow", "x-queue-type"],
                arguments.EnumerateObject().Select(argument => argument.Name).Order());
            Assert.Equal(PaymentQueueTopology.DeadLetterExchangeName, arguments.GetProperty("x-dead-letter-exchange").GetString());
            Assert.Equal(PaymentQueueTopology.DeadLetterRoutingKey, arguments.GetProperty("x-dead-letter-routing-key").GetString());
            Assert.Equal("at-least-once", arguments.GetProperty("x-dead-letter-strategy").GetString());
            Assert.Equal("reject-publish", arguments.GetProperty("x-overflow").GetString());

            Assert.Equal(
                new[]
                {
                    MessageRoutingKeys.PaymentFailed,
                    MessageRoutingKeys.PaymentSucceeded,
                    MessageRoutingKeys.RefundFailed,
                    MessageRoutingKeys.RefundSucceeded
                },
                (await rabbitMq.GetQueueBindingsAsync(PaymentQueueTopology.QueueName))
                    .Where(binding => binding.Source == RabbitMqFixture.ExchangeName)
                    .Select(binding => binding.RoutingKey)
                    .Order());
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    [Fact]
    public async Task DuplicatedRefundSucceeded_IsAppliedOnce()
    {
        var order = await _host.CreatePaidOrderAsync(10, 6, 4);
        var a = order.SellerOrders[0];
        await _host.RejectAsync(a.Id, a.SellerId);
        var message = ApiTestHost.RefundSucceededFor(await _host.GetRefundRequestAsync(order, a));
        var body = JsonSerializer.SerializeToUtf8Bytes(message);

        var consumer = await StartConsumerAsync();

        try
        {
            for (var i = 0; i < 2; i++)
            {
                await rabbitMq.PublishAsync(
                    RabbitMqFixture.ExchangeName,
                    MessageRoutingKeys.RefundSucceeded,
                    message.MessageId.ToString(),
                    nameof(RefundSucceeded),
                    body);
            }

            await Eventually.WaitAsync(
                async () => (await _host.GetSellerOrderAsync(a.Id)).RefundStatus == SellerOrderRefundStatus.Succeeded,
                Timeout);
            await Eventually.WaitAsync(
                async () => await rabbitMq.CountReadyAsync(PaymentQueueTopology.QueueName) == 0,
                Timeout);

            // A later event on the same queue proves both copies were handled.
            var b = order.SellerOrders[1];
            await _host.RejectAsync(b.Id, b.SellerId);
            var sentinel = ApiTestHost.RefundFailedFor(await _host.GetRefundRequestAsync(order, b));
            await rabbitMq.PublishAsync(
                RabbitMqFixture.ExchangeName,
                MessageRoutingKeys.RefundFailed,
                sentinel.MessageId.ToString(),
                nameof(RefundFailed),
                JsonSerializer.SerializeToUtf8Bytes(sentinel));
            await Eventually.WaitAsync(
                async () => (await _host.GetSellerOrderAsync(b.Id)).RefundStatus == SellerOrderRefundStatus.Failed,
                Timeout);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }

        Assert.Equal(1, await _host.CountInboxMessagesAsync(message.MessageId));
        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, (await _host.GetOrderAsync(order.OrderId)).PaymentStatus);
        Assert.Equal(0u, await rabbitMq.CountReadyAsync(PaymentQueueTopology.DeadLetterQueueName));
    }

    [Fact]
    public async Task Publisher_SendsTheMessageType_AndIdentity()
    {
        const string queue = "tests.refund-requested-probe";
        await using (var connection = await rabbitMq.CreateConnectionFactory().CreateConnectionAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await channel.ExchangeDeclareAsync(RabbitMqFixture.ExchangeName, ExchangeType.Direct, durable: true);
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
            await channel.QueueBindAsync(queue, RabbitMqFixture.ExchangeName, MessageRoutingKeys.RefundRequested);
        }

        try
        {
            var messageId = Guid.NewGuid();
            var publisher = new RabbitMqPublisher(Options());

            await publisher.PublishAsync(
                messageId, nameof(RefundRequested), MessageRoutingKeys.RefundRequested, "{}", CancellationToken.None);

            var received = await rabbitMq.PeekAsync(queue);
            Assert.NotNull(received);
            Assert.Equal(messageId.ToString(), received.BasicProperties.MessageId);
            Assert.Equal(nameof(RefundRequested), received.BasicProperties.Type);
            Assert.Equal(DeliveryModes.Persistent, received.BasicProperties.DeliveryMode);
            Assert.Equal("{}", Encoding.UTF8.GetString(received.Body.Span));
        }
        finally
        {
            await rabbitMq.DeleteQueuesAsync(queue);
        }
    }

    [Fact]
    public async Task UnroutableRefundCommand_IsNotMarkedPublished()
    {
        var publisher = new RabbitMqPublisher(Options());

        // Nothing is bound to refund.requested: the mandatory publish is returned.
        var exception = await Assert.ThrowsAnyAsync<PublishException>(() => publisher.PublishAsync(
            Guid.NewGuid(), nameof(RefundRequested), MessageRoutingKeys.RefundRequested, "{}", CancellationToken.None));
        Assert.True(exception.IsReturn);

        // Through the outbox processor: the rejection's command stays unprocessed.
        var order = await _host.CreatePaidOrderAsync(10, 5);
        var a = order.SellerOrders[0];
        await _host.RejectAsync(a.Id, a.SellerId);

        var processor = new OutboxProcessor(_host.ScopeFactory, publisher, NullLogger<OutboxProcessor>.Instance);
        await processor.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2));
        await processor.StopAsync(CancellationToken.None);

        var (message, _) = Assert.Single(await _host.GetRefundRequestsAsync(order.OrderId));
        Assert.Null(message.ProcessedAtUtc);
    }
}
