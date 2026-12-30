namespace ECommerce.FakePaymentProvider.Configuration;

public sealed class FakeProviderOptions
{
    public const string SectionName = "FakePaymentProvider";

    public const int MinimumMerchantApiKeyLength = 32;

    /// <summary>
    /// Key the merchant (PaymentService) must send in
    /// <c>X-Internal-Api-Key</c> to call the provider's server-to-server
    /// API (session creation and refunds). The customer-facing checkout page
    /// does not use it.
    /// </summary>
    public string MerchantApiKey { get; set; } = string.Empty;

    public RefundSimulationOptions Refunds { get; set; } = new();
}

public sealed class RefundSimulationOptions
{
    /// <summary>
    /// When set, a refund of exactly this amount is declined
    /// (<c>Refund.Declined</c>). Disabled by default; used to simulate a
    /// business rejection by the provider.
    /// </summary>
    public decimal? DeclinedAmount { get; set; }
}
