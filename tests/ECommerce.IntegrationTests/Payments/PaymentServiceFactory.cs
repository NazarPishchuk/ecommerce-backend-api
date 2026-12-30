using ECommerce.PaymentService.Controllers;
using ECommerce.PaymentService.Persistence;
using ECommerce.PaymentService.Providers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// PaymentService in-process, on its own SQL Server database, with the given
/// payment provider (a fake, or a client of the real provider) and without
/// background workers (outbox, RabbitMQ). Uses <paramref name="timeProvider"/>
/// when given. Runs in the "Testing" environment, so no local settings or
/// user secrets are loaded.
/// </summary>
public sealed class PaymentServiceFactory(
    string connectionString,
    IPaymentProvider provider,
    TimeProvider? timeProvider = null) : WebApplicationFactory<PaymentController>
{
    public const string InternalApiKey = "integration-tests-internal-api-key-0123456789";

    public const string WebhookSecret = "integration-tests-webhook-secret";

    /// <summary>Merchant key PaymentService sends to the provider's API.</summary>
    public const string ProviderApiKey = "integration-tests-provider-api-key-0123456789";

    public const string StorefrontUrl = "http://storefront.test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("PaymentService:InternalApiKey", InternalApiKey);
        builder.UseSetting("ConnectionStrings:PaymentDbConnectionString", connectionString);
        builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
        builder.UseSetting("FakePaymentProvider:BaseUrl", "http://provider.test/");
        builder.UseSetting("FakePaymentProvider:WebhookSecret", WebhookSecret);
        builder.UseSetting("FakePaymentProvider:ApiKey", ProviderApiKey);
        // The trailing slash must not end up in the return URL.
        builder.UseSetting("Storefront:BaseUrl", $"{StorefrontUrl}/");
        builder.UseSetting("RabbitMq:HostName", "rabbitmq.test");
        builder.UseSetting("RabbitMq:UserName", "test");
        builder.UseSetting("RabbitMq:Password", "test");
        builder.UseSetting("RabbitMq:ExchangeName", "test");

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IPaymentProvider>();
            services.AddSingleton<IPaymentProvider>(provider);

            if (timeProvider is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            }
        });
    }

    public async Task MigrateAsync()
    {
        await using var scope = Services.CreateAsyncScope();

        await scope.ServiceProvider
            .GetRequiredService<PaymentDbContext>()
            .Database.MigrateAsync();
    }

    public HttpClient CreateInternalClient(string apiKey = InternalApiKey)
    {
        var client = CreateDefaultClient(new Uri("http://localhost/"));
        client.DefaultRequestHeaders.Add("X-Internal-Api-Key", apiKey);

        return client;
    }
}
