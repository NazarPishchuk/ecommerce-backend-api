namespace ECommerce.Application.Interfaces;

public interface IOutboxWriter
{
    void Add<T>(T message, string routingKey);

    /// <summary>
    /// Adds a message whose payload carries its own message id: the outbox
    /// row (and so the published MessageId) uses <paramref name="messageId"/>.
    /// </summary>
    void Add<T>(Guid messageId, T message, string routingKey);
}
