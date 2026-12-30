namespace ECommerce.FakePaymentProvider.Entities;

public class PaymentSession
{
    public const int MaxReturnUrlLength = 2048;

    public string Id { get; init; } = $"fake_{Guid.NewGuid():N}";

    public Guid PaymentId { get; init; }

    public decimal Amount { get; init; }

    public string Currency { get; init; } = string.Empty;

    /// <summary>
    /// Absolute deadline sent by the merchant. A successful payment is
    /// accepted only before it; it is never extended.
    /// </summary>
    public DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>
    /// Where the customer is sent after the result was delivered. Set by the
    /// merchant when the session is created and never changed.
    /// </summary>
    public string? ReturnUrl { get; init; }

    public FakePaymentStatus Status { get; init; } =
        FakePaymentStatus.Pending;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? PaidAt { get; init; }
}
