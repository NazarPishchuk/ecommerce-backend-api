namespace ECommerce.PaymentService.Providers;

/// <summary>
/// Business answer of the provider to a session creation request.
/// Transport failures and answers that cannot be interpreted are thrown
/// as exceptions; the session may or may not exist in that case.
/// </summary>
public abstract record PaymentProviderResult
{
    private PaymentProviderResult()
    {
    }

    /// <summary>The session exists (created now or earlier).</summary>
    public sealed record SessionCreated(
        string ProviderPaymentId,
        string PaymentUrl) : PaymentProviderResult;

    /// <summary>
    /// No session exists and the deadline had passed when the provider
    /// received the request, so none was created.
    /// </summary>
    public sealed record SessionExpired : PaymentProviderResult;
}
