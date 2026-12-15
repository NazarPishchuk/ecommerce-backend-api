namespace ECommerce.Application.Payments;

public sealed record PaymentGatewayRequest(
    Guid PaymentId,
    int OrderId,
    decimal Amount,
    string Currency);

/// <summary>
/// Outcome of asking the payment service to create (or return) one payment
/// attempt. Business results describe the requested attempt; anything the
/// caller cannot interpret reliably is a <see cref="TransportFailure"/>, and
/// the attempt may or may not exist.
/// </summary>
public abstract record PaymentGatewayResult
{
    private PaymentGatewayResult()
    {
    }

    /// <summary>The attempt exists and is waiting for the customer.</summary>
    public sealed record Pending(
        Guid PaymentId,
        string PaymentUrl) : PaymentGatewayResult;

    /// <summary>The attempt has already succeeded (terminal).</summary>
    public sealed record AttemptSucceeded(
        Guid PaymentId) : PaymentGatewayResult;

    /// <summary>The attempt has failed and can never succeed (terminal).</summary>
    public sealed record AttemptFailed(
        Guid PaymentId) : PaymentGatewayResult;

    /// <summary>
    /// The payment service refused the request for a business reason; the
    /// attempt was not created with the given parameters.
    /// </summary>
    public sealed record Rejected(
        string Code) : PaymentGatewayResult;

    /// <summary>
    /// Timeout, network error, unexpected status code or body. The result of
    /// the request is unknown.
    /// </summary>
    public sealed record TransportFailure(
        string Reason) : PaymentGatewayResult;
}
