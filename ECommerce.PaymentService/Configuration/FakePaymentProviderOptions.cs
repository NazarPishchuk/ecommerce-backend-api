namespace ECommerce.PaymentService.Configuration;

public sealed class FakePaymentProviderOptions
{
    public const string SectionName = "FakePaymentProvider";

    public const int MinimumApiKeyLength = 32;

    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>
    /// Merchant key sent to the provider in <c>X-Internal-Api-Key</c> for
    /// its server-to-server API (session creation and refunds).
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}
