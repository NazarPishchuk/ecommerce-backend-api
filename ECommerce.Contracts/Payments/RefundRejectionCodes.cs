namespace ECommerce.Contracts.Payments;

/// <summary>
/// Machine-readable codes of refund requests that PaymentService rejects
/// before any money moves. <see cref="ExceedsRefundableAmount"/> is stored as
/// the failure code of a terminal Failed refund and published in
/// <c>RefundFailed</c>; the other codes describe requests that contradict the
/// stored payment or refund and are dead-lettered for manual handling.
/// </summary>
public static class RefundRejectionCodes
{
    /// <summary>No payment exists with the given id.</summary>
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
