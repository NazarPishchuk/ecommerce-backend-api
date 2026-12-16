using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.FakePaymentProvider.DTOs;

/// <summary>
/// The stored refund. <see cref="Status"/> is <c>Succeeded</c> or
/// <c>Failed</c>; <see cref="FailureCode"/> is set only for a failure.
/// </summary>
public record RefundResultDto(
    Guid RefundId,
    string ProviderPaymentId,
    string ProviderRefundId,
    decimal Amount,
    string Currency,
    string Status,
    string? FailureCode)
{
    public static RefundResultDto From(ProviderRefund refund) =>
        new(
            refund.RefundId,
            refund.ProviderPaymentId,
            refund.Id,
            refund.Amount,
            refund.Currency,
            refund.Status.ToString(),
            refund.FailureCode);
}
