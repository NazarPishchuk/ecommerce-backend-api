using System.ComponentModel.DataAnnotations;

namespace ECommerce.Api.RateLimiting;

/// <summary>
/// Requests allowed per minute and partition. There are no defaults: a
/// missing or non-positive limit stops the application at startup.
/// </summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    [Range(1, int.MaxValue)]
    public int GlobalPerMinute { get; init; }

    [Range(1, int.MaxValue)]
    public int LoginPerMinute { get; init; }

    [Range(1, int.MaxValue)]
    public int RegisterPerMinute { get; init; }

    [Range(1, int.MaxValue)]
    public int ResendConfirmationPerMinute { get; init; }

    [Range(1, int.MaxValue)]
    public int CheckoutPerMinute { get; init; }

    [Range(1, int.MaxValue)]
    public int PaymentPerMinute { get; init; }

    [Range(1, int.MaxValue)]
    public int ImageUploadPerMinute { get; init; }
}
