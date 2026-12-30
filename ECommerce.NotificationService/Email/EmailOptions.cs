namespace ECommerce.NotificationService.Email;

public sealed class EmailOptions
{
    public const string SectionName = "Email";
    
    public string Host { get; init; } = null!;
    public int Port { get; init; }

    public string UserName { get; init; } = null!;
    public string Password { get; init; } = null!;
    public bool UseAuthentication { get; init; } = true;
    public bool UseStartTls { get; init; } = true;

    public string FromEmail { get; init; } = null!;
    public string FromName { get; init; } = null!;

    /// <summary>Browser-facing address of the store, used in the links of emails.</summary>
    public string StorefrontUrl { get; init; } = null!;

    public bool HasValidStorefrontUrl() =>
        Uri.TryCreate(StorefrontUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
