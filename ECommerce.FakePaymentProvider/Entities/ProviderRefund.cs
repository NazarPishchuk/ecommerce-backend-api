namespace ECommerce.FakePaymentProvider.Entities;

/// <summary>
/// One refund request of the merchant, identified by the merchant's refund
/// id. Immutable once stored: repeating the request returns it unchanged.
/// </summary>
public sealed class ProviderRefund
{
    public string Id { get; init; } = $"fake_re_{Guid.NewGuid():N}";

    public Guid RefundId { get; init; }

    public string ProviderPaymentId { get; init; } = string.Empty;

    public decimal Amount { get; init; }

    public string Currency { get; init; } = string.Empty;

    public ProviderRefundStatus Status { get; init; }

    /// <summary>Set only for <see cref="ProviderRefundStatus.Failed"/>.</summary>
    public string? FailureCode { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}
