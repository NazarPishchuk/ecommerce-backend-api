namespace ECommerce.Contracts.Messaging;

/// <summary>
/// Outcome: the refund <see cref="RefundId"/> definitively failed and moved
/// no money. Published once, atomically with the refund's first terminal
/// status in PaymentService. <see cref="FailureCode"/> is a stable machine
/// code (the provider's code or a <c>RefundRejectionCodes</c> value), never
/// an exception message.
/// </summary>
public sealed record RefundFailed(
    Guid MessageId,
    Guid RefundId,
    Guid PaymentId,
    int OrderId,
    decimal Amount,
    string Currency,
    string FailureCode,
    DateTime FailedAtUtc,
    DateTime OccurredAtUtc);
