namespace ECommerce.Contracts.Payments;

/// <summary>
/// Machine-readable business error codes returned by PaymentService's
/// refund endpoint (HTTP 404/409 with a <c>code</c> field). Nothing is
/// stored for such a request. Any other failure is a transport failure for
/// the caller, which should repeat the request with the same refund id.
/// </summary>
public static class RefundApiErrorCodes
{
    /// <summary>No payment exists with the given id (HTTP 404).</summary>
    public const string PaymentNotFound =
        "Refund.PaymentNotFound";

    /// <summary>The refund id exists with another payment, amount or currency.</summary>
    public const string ParametersMismatch =
        "Refund.ParametersMismatch";

    /// <summary>The payment has not succeeded, so there is nothing to refund.</summary>
    public const string PaymentNotRefundable =
        "Refund.PaymentNotRefundable";

    public const string CurrencyMismatch =
        "Refund.CurrencyMismatch";

    /// <summary>
    /// Pending and succeeded refunds of the payment plus this one would
    /// exceed the paid amount.
    /// </summary>
    public const string ExceedsRefundableAmount =
        "Refund.ExceedsRefundableAmount";
}
