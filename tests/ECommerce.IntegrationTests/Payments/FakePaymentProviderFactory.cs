using ECommerce.FakePaymentProvider.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ProviderEntryPoint = ECommerce.FakePaymentProvider.Controllers.PaymentsController;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>
/// The real FakePaymentProvider in-process, on its own clock. Its webhooks
/// go through <paramref name="webhookHandler"/> (typically PaymentService's
/// test server), created when the first webhook is sent.
/// </summary>
public sealed class FakePaymentProviderFactory(
    TimeProvider timeProvider,
    Func<HttpMessageHandler> webhookHandler,
    decimal? declinedRefundAmount = null) : WebApplicationFactory<ProviderEntryPoint>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("FakePaymentProvider:MerchantApiKey", PaymentServiceFactory.ProviderApiKey);

        if (declinedRefundAmount is not null)
        {
            builder.UseSetting(
                "FakePaymentProvider:Refunds:DeclinedAmount",
                declinedRefundAmount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        builder.UseSetting("FakePaymentProvider:PublicBaseUrl", "http://provider.test");
        builder.UseSetting("FakePaymentProvider:PaymentServiceWebhookUrl", "http://localhost/api/payments/webhook");
        builder.UseSetting("FakePaymentProvider:WebhookSecret", PaymentServiceFactory.WebhookSecret);

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(timeProvider);

            services.AddHttpClient<IPaymentWebhookSender, PaymentWebhookSender>()
                .ConfigurePrimaryHttpMessageHandler(webhookHandler);
        });
    }

    public async Task<TResult> UseSessionsAsync<TResult>(
        Func<IPaymentSessionService, Task<TResult>> action)
    {
        await using var scope = Services.CreateAsyncScope();

        return await action(
            scope.ServiceProvider.GetRequiredService<IPaymentSessionService>());
    }

    public IPaymentSessionStore Store => Services.GetRequiredService<IPaymentSessionStore>();
}
