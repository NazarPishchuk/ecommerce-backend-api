using ECommerce.PaymentService.DTOs;

namespace ECommerce.PaymentService.Services;

public enum PaymentCreationStatus
{
    Created,
    Existing,
    ParametersMismatch,
    OrderHasAnotherActivePayment,

    /// <summary>
    /// The deadline has passed and the attempt has no usable session: no
    /// session was created and no URL is returned. Nothing was changed.
    /// </summary>
    Expired
}

public sealed record PaymentCreationResult(
    PaymentCreationStatus Status,
    CreatePaymentResultDto? Payment);
