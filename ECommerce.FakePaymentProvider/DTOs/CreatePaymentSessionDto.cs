
using System.ComponentModel.DataAnnotations;
using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.FakePaymentProvider.DTOs;

public record CreatePaymentSessionDto : IValidatableObject
{
    public Guid PaymentId { get; init; }

    [Range(typeof(decimal), "0.01", "999999999.99",
        ParseLimitsInInvariantCulture = true)]
    public decimal Amount { get; init; }

    [Required]
    [RegularExpression(@"^[A-Za-z]{3}$")]
    public string Currency { get; init; } = string.Empty;

    /// <summary>
    /// Absolute deadline after which the payment cannot succeed.
    /// </summary>
    public DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>
    /// Optional absolute http(s) address the customer is sent to once the
    /// result was delivered. Not part of the session's identity: an existing
    /// session keeps the address it was created with.
    /// </summary>
    [StringLength(PaymentSession.MaxReturnUrlLength)]
    public string? ReturnUrl { get; init; }

    public IEnumerable<ValidationResult> Validate(
        ValidationContext validationContext)
    {
        if (PaymentId == Guid.Empty)
        {
            yield return new ValidationResult(
                "PaymentId is required.",
                [nameof(PaymentId)]);
        }

        if (ExpiresAtUtc == default)
        {
            yield return new ValidationResult(
                "ExpiresAtUtc is required.",
                [nameof(ExpiresAtUtc)]);
        }

        if (decimal.Round(Amount, 2) != Amount)
        {
            yield return new ValidationResult(
                "Amount must have at most two decimal places.",
                [nameof(Amount)]);
        }

        if (ReturnUrl is not null && !IsHttpUrl(ReturnUrl))
        {
            yield return new ValidationResult(
                "ReturnUrl must be an absolute http or https URL.",
                [nameof(ReturnUrl)]);
        }
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
