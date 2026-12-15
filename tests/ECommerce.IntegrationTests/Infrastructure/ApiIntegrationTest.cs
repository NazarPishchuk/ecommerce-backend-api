using System.Collections.Concurrent;
using ECommerce.Application.Payments;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// Base class of tests against the Api's order and payment services.
/// Each test class gets its own migrated database (created once); every
/// test seeds its own users, products and orders, and gets a gateway fake
/// that answers <see cref="PaymentGatewayResult.Pending"/> by default.
/// </summary>
[Collection(SqlServerCollection.Name)]
public abstract class ApiIntegrationTest(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<Type, Lazy<Task<ApiTestHost>>> Hosts = new();

    protected ApiTestHost Host { get; private set; } = null!;

    protected FakePaymentGateway Gateway => Host.PaymentGateway;

    public async Task InitializeAsync()
    {
        Host = await Hosts.GetOrAdd(
            GetType(),
            type => new Lazy<Task<ApiTestHost>>(() =>
                ApiTestHost.CreateAsync(
                    sqlServer.CreateConnectionString(type.Name)))).Value;

        Gateway.Reset();
        Host.StockFaults.Reset();
    }

    public Task DisposeAsync() => Task.CompletedTask;
}
