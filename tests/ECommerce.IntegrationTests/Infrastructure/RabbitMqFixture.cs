using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// A real RabbitMQ 4 broker (with the management plugin) for one test
/// class. Queue arguments and bindings are read through the management
/// API; message counts through AMQP (management statistics lag behind).
/// The credentials exist only inside this throwaway container.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    public const string UserName = "refund-tests";
    public const string Password = "refund-tests-only";
    public const string ExchangeName = "ecommerce.notifications";
    private const int ManagementPort = 15672;

    private readonly RabbitMqContainer _container =
        new RabbitMqBuilder("rabbitmq:4-management")
            .WithUsername(UserName)
            .WithPassword(Password)
            .WithPortBinding(ManagementPort, true)
            .Build();

    private HttpClient _management = null!;

    public string HostName => _container.Hostname;

    public int Port => _container.GetMappedPublicPort(5672);

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        _management = new HttpClient
        {
            BaseAddress = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(ManagementPort)}/api/")
        };
        _management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{UserName}:{Password}")));

        await Eventually.WaitAsync(async () =>
        {
            try
            {
                using var response = await _management.GetAsync("overview");
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(60));
    }

    public async Task DisposeAsync()
    {
        _management.Dispose();
        await _container.DisposeAsync();
    }

    public ConnectionFactory CreateConnectionFactory() => new()
    {
        HostName = HostName,
        Port = Port,
        UserName = UserName,
        Password = Password
    };

    /// <summary>The queue as the management API reports it, or null if it does not exist.</summary>
    public async Task<JsonElement?> GetQueueAsync(string name)
    {
        using var response = await _management.GetAsync($"queues/%2F/{Uri.EscapeDataString(name)}");

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>(source exchange, routing key) of every binding of the queue except the default one.</summary>
    public async Task<IReadOnlyList<(string Source, string RoutingKey)>> GetQueueBindingsAsync(string name)
    {
        var bindings = await _management.GetFromJsonAsync<JsonElement>(
            $"queues/%2F/{Uri.EscapeDataString(name)}/bindings");

        return bindings.EnumerateArray()
            .Select(binding => (binding.GetProperty("source").GetString()!, binding.GetProperty("routing_key").GetString()!))
            .Where(binding => binding.Item1.Length > 0)
            .ToList();
    }

    /// <summary>(destination queue, routing key) of every binding from the exchange.</summary>
    public async Task<IReadOnlyList<(string Destination, string RoutingKey)>> GetExchangeBindingsAsync(string exchange)
    {
        var bindings = await _management.GetFromJsonAsync<JsonElement>(
            $"exchanges/%2F/{Uri.EscapeDataString(exchange)}/bindings/source");

        return bindings.EnumerateArray()
            .Select(binding => (binding.GetProperty("destination").GetString()!, binding.GetProperty("routing_key").GetString()!))
            .ToList();
    }

    /// <summary>Ready messages of the queue (AMQP passive declare); null if it does not exist.</summary>
    public async Task<uint?> CountReadyAsync(string queue)
    {
        await using var connection = await CreateConnectionFactory().CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        try
        {
            return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount;
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            return null;
        }
    }

    public async Task DeleteQueuesAsync(params string[] queues)
    {
        await using var connection = await CreateConnectionFactory().CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        foreach (var queue in queues)
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false);
    }

    /// <summary>Publishes persistently and mandatory, and waits for the broker's confirmation.</summary>
    public async Task PublishAsync(
        string exchange,
        string routingKey,
        string? messageId,
        string? type,
        byte[] body,
        IDictionary<string, object?>? headers = null)
    {
        await using var connection = await CreateConnectionFactory().CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));

        await channel.BasicPublishAsync(
            exchange,
            routingKey,
            mandatory: true,
            new BasicProperties
            {
                MessageId = messageId,
                Type = type,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                Headers = headers
            },
            body);
    }

    /// <summary>
    /// Reads the first ready message of the queue and puts it back
    /// (basic.get, then nack with requeue).
    /// </summary>
    public async Task<BasicGetResult?> PeekAsync(string queue)
    {
        await using var connection = await CreateConnectionFactory().CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var message = await channel.BasicGetAsync(queue, autoAck: false);

        if (message is not null)
            await channel.BasicNackAsync(message.DeliveryTag, multiple: false, requeue: true);

        return message;
    }
}

public static class Eventually
{
    public static async Task WaitAsync(Func<Task<bool>> condition, TimeSpan timeout, string? because = null)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Condition not met within {timeout}. {because}");

            await Task.Delay(100);
        }
    }
}
