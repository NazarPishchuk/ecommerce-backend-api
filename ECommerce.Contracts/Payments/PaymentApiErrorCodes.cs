namespace ECommerce.Contracts.Payments;

/// <summary>
/// Machine-readable business error codes returned by PaymentService's
/// payment creation endpoint (HTTP 409 with a <c>code</c> field).
/// Any other failure is a transport failure for the caller.
/// </summary>
public static class PaymentApiErrorCodes
{
    public const string ParametersMismatch =
        "Payment.ParametersMismatch";

    public const string OrderHasAnotherActivePayment =
        "Payment.OrderHasAnotherActivePayment";
}
