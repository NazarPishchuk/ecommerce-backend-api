using ECommerce.Application.Interfaces;
using System.Text.Json;

namespace ECommerce.Infrastructure.Persistence.Outbox;

public sealed class OutboxWriter(ECommerceDbContext dbContext) : IOutboxWriter
{
    public void Add<T>(T message, string routingKey) =>
        Add(Guid.NewGuid(), message, routingKey);

    public void Add<T>(Guid messageId, T message, string routingKey)
    {
        var outboxMessage = new OutboxMessage
        {
            Id = messageId,
            Type = typeof(T).Name,
            RoutingKey = routingKey,
            Payload = JsonSerializer.Serialize(message),
            OccurredAtUtc = DateTimeOffset.UtcNow
        };

        dbContext.OutboxMessages.Add(outboxMessage);
    }
}
