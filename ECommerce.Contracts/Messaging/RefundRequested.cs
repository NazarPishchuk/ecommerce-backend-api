namespace ECommerce.Contracts.Messaging;

/// <summary>
/// Command: refund <see cref="Amount"/> of a succeeded payment.
/// <para>
/// <see cref="RefundId"/> is the financial idempotency key. It is generated
/// once by the requester, never regenerated (not even after a timeout), and
/// becomes the refund's id in PaymentService and at the provider.
/// <see cref="MessageId"/> only identifies this message (tracing, envelope
/// validation); two messages with the same RefundId describe the same refund.
/// </para>
/// </summary>
public sealed record RefundRequested(
    Guid MessageId,
    Guid RefundId,
    Guid PaymentId,
    int OrderId,
    decimal Amount,
    string Currency,
    DateTime RequestedAtUtc);
