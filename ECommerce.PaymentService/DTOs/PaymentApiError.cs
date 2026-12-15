namespace ECommerce.PaymentService.DTOs;

public record PaymentApiError(
    string Code,
    string Error);
