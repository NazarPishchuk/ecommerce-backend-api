namespace ECommerce.FakePaymentProvider.DTOs;

/// <summary>
/// Machine-readable reasons for refusing a request (HTTP 404/409 with a
/// <c>code</c> field). Nothing is stored for such a request.
/// </summary>
public static class ProviderErrorCodes
{
    /// <summary>No session exists and its deadline has passed; none was created.</summary>
    public const string SessionExpired = "Session.Expired";

    /// <summary>A session with this payment id exists with other parameters.</summary>
    public const string ParametersMismatch = "Session.ParametersMismatch";

    /// <summary>No payment session exists with the given provider payment id.</summary>
    public const string PaymentNotFound = "Payment.NotFound";

    /// <summary>A refund with this refund id exists with other parameters.</summary>
    public const string RefundParametersMismatch = "Refund.ParametersMismatch";
}

/// <summary>
/// Reasons stored on a <c>Failed</c> refund. The refund exists, is returned
/// with <c>201</c>/<c>200</c> and is final: a new attempt needs a new refund id.
/// </summary>
public static class RefundFailureCodes
{
    public const string PaymentNotSucceeded = "Refund.PaymentNotSucceeded";

    public const string CurrencyMismatch = "Refund.CurrencyMismatch";

    public const string ExceedsRefundableAmount = "Refund.ExceedsRefundableAmount";

    /// <summary>Simulated business rejection (configured decline amount).</summary>
    public const string Declined = "Refund.Declined";
}

public record ProviderError(string Code, string Error);
