namespace ECommerce.PaymentService.Configuration;

public sealed class StorefrontOptions
{
    public const string SectionName = "Storefront";

    /// <summary>
    /// Browser-facing address of the store. The customer is sent back here
    /// after paying, so it comes only from configuration, never from a request.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    public bool IsValid() =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public string GetOrderUrl(int orderId) =>
        $"{BaseUrl.TrimEnd('/')}/orders/{orderId}";
}
