using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.FakePaymentProvider.Services;

public class PaymentSessionService(
    IPaymentSessionStore sessionStore,
    IPaymentWebhookSender webhookSender,
    IConfiguration configuration) : IPaymentSessionService
{
    public async Task<CreatePaymentSessionResult> CreateSessionAsync(
        CreatePaymentSessionDto dto,
        CancellationToken cancellationToken)
    {
        var baseUrl =
            configuration["FakePaymentProvider:PublicBaseUrl"]
            ?? throw new InvalidOperationException(
                "PublicBaseUrl is not configured.");

        var creation = await sessionStore.GetOrCreateAsync(
            dto.PaymentId,
            dto.Amount,
            dto.Currency.ToUpperInvariant(),
            dto.ExpiresAtUtc,
            dto.ReturnUrl,
            cancellationToken);

        if (creation.Session is null)
            return new CreatePaymentSessionResult(creation.Status, null);

        var paymentUrl =
            $"{baseUrl.TrimEnd('/')}/pay/{creation.Session.Id}";

        return new CreatePaymentSessionResult(
            creation.Status,
            new CreatePaymentSessionResultDto(
                creation.Session.Id,
                paymentUrl));
    }

    public async Task<GetPaymentSessionDto?> GetSessionAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var session = await sessionStore.GetByIdAsync(id, cancellationToken);

        if (session is null)
            return null;

        return new GetPaymentSessionDto(
            session.Id,
            session.Amount,
            session.Currency,
            session.Status,
            session.ExpiresAtUtc,
            session.ReturnUrl);
    }

    /// <summary>
    /// Completes a pending session and reports its terminal status to the
    /// merchant. The store commits the outcome first, so no transaction is
    /// open during the webhook call and a failed delivery cannot undo it. A
    /// terminal session never changes; repeating the call resends its result
    /// (also after the deadline).
    /// </summary>
    public async Task<SessionCompletionResult> CompleteSessionAsync(
        string id,
        bool succeeded,
        CancellationToken cancellationToken)
    {
        var completion = await sessionStore.CompleteAsync(
            id,
            succeeded,
            cancellationToken);

        if (completion.Session is not null)
        {
            await webhookSender.SendAsync(
                completion.Session,
                cancellationToken);
        }

        return completion.Result;
    }
}
