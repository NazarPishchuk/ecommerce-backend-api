using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.FakePaymentProvider.DTOs;

public record CreatePaymentSessionResultDto(
    string ProviderPaymentId,
    string PaymentUrl);

public sealed record CreatePaymentSessionResult(
    SessionCreationStatus Status,
    CreatePaymentSessionResultDto? Session);
