using ECommerce.Api.Controllers;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Orders;
using ECommerce.Infrastructure.Persistence.Outbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// ECommerce.Api in-process (Program.cs as is) on an already migrated
/// database. Runs in the "Testing" environment, so no local settings or
/// user secrets are loaded. Only the application workers that need
/// RabbitMQ or change orders in the background are not started; every
/// other hosted service runs.
/// </summary>
public sealed class ApiFactory(string connectionString, string? uploadsPath = null)
    : WebApplicationFactory<ProductsController>
{
    private static readonly Type[] DisabledWorkers =
    [
        typeof(OutboxProcessor),
        typeof(PaymentEventsConsumer),
        typeof(ExpiredOrderCancellationWorker)
    ];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("ConnectionStrings:ECommerceDbConnectionString", connectionString);
        builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
        // Outside the source tree, where the default folder would be created.
        builder.UseSetting(
            "ImageStorage:RootPath",
            uploadsPath ?? Path.Combine(Path.GetTempPath(), "ecommerce-api-tests-uploads"));
        builder.UseSetting("Seq:ServerUrl", "http://seq.test");
        builder.UseSetting("Jwt:Issuer", "integration-tests");
        builder.UseSetting("Jwt:Audience", "integration-tests");
        builder.UseSetting("Jwt:Key", "integration-tests-jwt-signing-key-0123456789");
        builder.UseSetting("PaymentService:BaseUrl", "http://payments.test/");
        builder.UseSetting("PaymentService:InternalApiKey", "integration-tests-internal-api-key-0123456789");
        builder.UseSetting("RabbitMq:HostName", "rabbitmq.test");
        builder.UseSetting("RabbitMq:Port", "5672");
        builder.UseSetting("RabbitMq:UserName", "test");
        builder.UseSetting("RabbitMq:Password", "test");
        builder.UseSetting("RabbitMq:ExchangeName", "test");

        builder.ConfigureTestServices(services =>
        {
            var workers = services
                .Where(descriptor =>
                    descriptor.ServiceType == typeof(IHostedService) &&
                    DisabledWorkers.Contains(descriptor.ImplementationType))
                .ToList();

            // Fails loudly if a worker is renamed or registered differently,
            // instead of silently starting it against the test database.
            if (workers.Count != DisabledWorkers.Length)
            {
                throw new InvalidOperationException(
                    $"Expected {DisabledWorkers.Length} application workers to disable, found {workers.Count}.");
            }

            foreach (var worker in workers)
                services.Remove(worker);
        });
    }
}
