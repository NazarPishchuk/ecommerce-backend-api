using ECommerce.PaymentService.DTOs;

namespace ECommerce.PaymentService.Services;

public enum RefundRequestStatus
{
    /// <summary>
    /// This request stored the refund. The DTO holds its current status. A
    /// request that would exceed the refundable amount is stored directly as
    /// Failed with <c>Refund.ExceedsRefundableAmount</c>.
    /// </summary>
    Created,

    /// <summary>The refund already existed with the same parameters.</summary>
    Existing,

    PaymentNotFound,

    /// <summary>The refund id exists with another payment, amount or currency.</summary>
    ParametersMismatch,

    /// <summary>The payment has not succeeded.</summary>
    PaymentNotRefundable,

    CurrencyMismatch
}

public sealed record RefundRequestResult(
    RefundRequestStatus Status,
    RefundDto? Refund);
