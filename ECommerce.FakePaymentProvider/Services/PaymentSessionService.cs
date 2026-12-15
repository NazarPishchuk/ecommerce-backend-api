using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;

namespace ECommerce.FakePaymentProvider.Services;

public class PaymentSessionService(
    IPaymentSessionStore sessionStore,
    IPaymentWebhookSender webhookSender,
    IConfiguration configuration,
    TimeProvider timeProvider) : IPaymentSessionService
{
    public CreatePaymentSessionResult CreateSession(
        CreatePaymentSessionDto dto)
    {
        var baseUrl =
            configuration["FakePaymentProvider:PublicBaseUrl"]
            ?? throw new InvalidOperationException(
                "PublicBaseUrl is not configured.");

        var creation = sessionStore.GetOrCreate(
            dto.PaymentId,
            dto.Amount,
            dto.Currency.ToUpperInvariant(),
            dto.ExpiresAtUtc);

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

    public GetPaymentSessionDto? GetSession(string id)
    {
        var session = sessionStore.GetById(id);

        if (session is null)
            return null;

        return new GetPaymentSessionDto(
            session.Id,
            session.Amount,
            session.Currency,
            session.Status,
            session.ExpiresAtUtc);
    }

    /// <summary>
    /// Completes a pending session and reports its terminal status to the
    /// merchant. The status and the deadline are checked under the session
    /// lock: a successful payment at or after the deadline fails the session
    /// instead. A terminal session never changes; repeating the call resends
    /// its result (also after the deadline).
    /// </summary>
    public async Task<SessionCompletionResult> CompleteSessionAsync(
        string id,
        bool succeeded,
        CancellationToken cancellationToken)
    {
        var session = sessionStore.GetById(id);

        if (session is null)
            return SessionCompletionResult.NotFound;

        var targetStatus = succeeded
            ? FakePaymentStatus.Succeeded
            : FakePaymentStatus.Failed;

        SessionCompletionResult result;

        lock (session)
        {
            if (session.Status != FakePaymentStatus.Pending)
            {
                if (session.Status != targetStatus)
                    return SessionCompletionResult.Conflict;

                result = SessionCompletionResult.AlreadyCompleted;
            }
            else
            {
                var now = timeProvider.GetUtcNow();

                if (succeeded && now >= session.ExpiresAtUtc)
                {
                    session.Status = FakePaymentStatus.Failed;
                    result = SessionCompletionResult.Expired;
                }
                else
                {
                    session.Status = targetStatus;

                    if (succeeded)
                        session.PaidAt = now.UtcDateTime;

                    result = SessionCompletionResult.Completed;
                }
            }
        }

        await webhookSender.SendAsync(
            session,
            cancellationToken);

        return result;
    }
}
