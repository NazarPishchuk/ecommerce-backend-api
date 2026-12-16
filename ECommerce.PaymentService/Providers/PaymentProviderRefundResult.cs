namespace ECommerce.PaymentService.Providers;

/// <summary>
/// Authoritative, final answer of the provider to a refund request: the
/// provider has stored the refund with this outcome. Transport failures,
/// rejections without a stored refund and answers that do not match the
/// request are thrown as exceptions; the refund may or may not exist then.
/// </summary>
public abstract record PaymentProviderRefundResult
{
    private PaymentProviderRefundResult()
    {
    }

    /// <summary>The money was refunded (now or by an earlier request).</summary>
    public sealed record Succeeded(string ProviderRefundId) : PaymentProviderRefundResult;

    /// <summary>The provider refused the refund; nothing was refunded.</summary>
    public sealed record Failed(
        string FailureCode,
        string? ProviderRefundId) : PaymentProviderRefundResult;
}
