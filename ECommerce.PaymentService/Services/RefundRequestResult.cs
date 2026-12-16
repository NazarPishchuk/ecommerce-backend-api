using ECommerce.PaymentService.DTOs;

namespace ECommerce.PaymentService.Services;

public enum RefundRequestStatus
{
    /// <summary>This request reserved the refund. The DTO holds its current status.</summary>
    Created,

    /// <summary>The refund already existed with the same parameters.</summary>
    Existing,

    PaymentNotFound,

    /// <summary>The refund id exists with another payment, amount or currency.</summary>
    ParametersMismatch,

    /// <summary>The payment has not succeeded.</summary>
    PaymentNotRefundable,

    CurrencyMismatch,

    /// <summary>Pending and succeeded refunds plus this one would exceed the payment.</summary>
    ExceedsRefundableAmount
}

public sealed record RefundRequestResult(
    RefundRequestStatus Status,
    RefundDto? Refund);
