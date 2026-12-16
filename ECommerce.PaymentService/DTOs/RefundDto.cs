using ECommerce.PaymentService.Domain;

namespace ECommerce.PaymentService.DTOs;

/// <summary>
/// Current state of one refund. <see cref="Status"/> is the stored status:
/// <c>Pending</c> means the outcome is not known yet and the amount stays
/// reserved; repeat the request with the same refund id to resolve it.
/// </summary>
public record RefundDto(
    Guid RefundId,
    Guid PaymentId,
    decimal Amount,
    string Currency,
    RefundStatus Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? FailureCode)
{
    public static RefundDto From(Refund refund) =>
        new(
            refund.Id,
            refund.PaymentId,
            refund.Amount,
            refund.Currency,
            refund.Status,
            refund.CreatedAtUtc,
            refund.CompletedAtUtc,
            refund.FailureCode);
}
