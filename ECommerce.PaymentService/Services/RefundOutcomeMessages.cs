using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Persistence.Outbox;

namespace ECommerce.PaymentService.Services;

/// <summary>
/// Builds the outbox message that announces a refund's first terminal status
/// (<c>RefundSucceeded</c> or <c>RefundFailed</c>). It is added in the same
/// transaction as that status, so the event is stored exactly when the
/// refund becomes final, whatever path completed it.
/// </summary>
public static class RefundOutcomeMessages
{
    public static OutboxMessage Create(
        Refund refund,
        int orderId,
        DateTimeOffset occurredAtUtc)
    {
        var completedAtUtc = refund.CompletedAtUtc?.UtcDateTime
            ?? throw new InvalidOperationException(
                $"Refund '{refund.Id}' is not final.");

        var messageId = Guid.NewGuid();

        var (type, routingKey, payload) = refund.Status switch
        {
            RefundStatus.Succeeded => (
                nameof(RefundSucceeded),
                MessageRoutingKeys.RefundSucceeded,
                JsonSerializer.Serialize(new RefundSucceeded(
                    messageId,
                    refund.Id,
                    refund.PaymentId,
                    orderId,
                    refund.Amount,
                    refund.Currency,
                    completedAtUtc,
                    occurredAtUtc.UtcDateTime))),

            RefundStatus.Failed => (
                nameof(RefundFailed),
                MessageRoutingKeys.RefundFailed,
                JsonSerializer.Serialize(new RefundFailed(
                    messageId,
                    refund.Id,
                    refund.PaymentId,
                    orderId,
                    refund.Amount,
                    refund.Currency,
                    refund.FailureCode
                        ?? throw new InvalidOperationException(
                            $"Failed refund '{refund.Id}' has no failure code."),
                    completedAtUtc,
                    occurredAtUtc.UtcDateTime))),

            _ => throw new InvalidOperationException(
                $"Refund '{refund.Id}' is not final.")
        };

        return new OutboxMessage
        {
            Id = messageId,
            Type = type,
            RoutingKey = routingKey,
            Payload = payload,
            OccurredAtUtc = occurredAtUtc
        };
    }
}
