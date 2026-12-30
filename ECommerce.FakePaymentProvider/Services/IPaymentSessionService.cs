using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.FakePaymentProvider.Services;

public interface IPaymentSessionService
{
    Task<CreatePaymentSessionResult> CreateSessionAsync(
        CreatePaymentSessionDto dto,
        CancellationToken cancellationToken);

    Task<GetPaymentSessionDto?> GetSessionAsync(
        string id,
        CancellationToken cancellationToken);

    Task<SessionCompletionResult> CompleteSessionAsync(
        string id,
        bool succeeded,
        CancellationToken cancellationToken);
}
