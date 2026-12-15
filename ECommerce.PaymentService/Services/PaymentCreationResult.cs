using ECommerce.PaymentService.DTOs;

namespace ECommerce.PaymentService.Services;

public enum PaymentCreationStatus
{
    Created,
    Existing,
    ParametersMismatch,
    OrderHasAnotherActivePayment
}

public sealed record PaymentCreationResult(
    PaymentCreationStatus Status,
    CreatePaymentResultDto? Payment);
