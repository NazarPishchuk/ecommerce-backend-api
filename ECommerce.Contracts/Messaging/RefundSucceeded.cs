namespace ECommerce.Contracts.Messaging;

/// <summary>
/// Outcome: the refund <see cref="RefundId"/> moved money. Published once,
/// atomically with the refund's first terminal status in PaymentService.
/// <see cref="CompletedAtUtc"/> is the confirmed completion time.
/// </summary>
public sealed record RefundSucceeded(
    Guid MessageId,
    Guid RefundId,
    Guid PaymentId,
    int OrderId,
    decimal Amount,
    string Currency,
    DateTime CompletedAtUtc,
    DateTime OccurredAtUtc);
