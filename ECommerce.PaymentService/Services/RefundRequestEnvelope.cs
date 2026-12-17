using System.Text.Json;
using System.Text.RegularExpressions;
using ECommerce.Contracts.Messaging;

namespace ECommerce.PaymentService.Services;

/// <summary>
/// Validates a <c>refund.requested</c> delivery before anything is read or
/// stored: the message type, the MessageId header (equal to the payload's)
/// and every payload field. The routing key is not trusted: a command
/// returning from a retry queue arrives with the same key as an original.
/// </summary>
public static partial class RefundRequestEnvelope
{
    public const decimal MaxAmount = 999_999_999.99m;

    public static bool TryRead(
        string? messageIdHeader,
        string? type,
        ReadOnlySpan<byte> body,
        out RefundRequested? message,
        out string? error)
    {
        message = null;

        if (type != nameof(RefundRequested))
            return Fail($"The message type '{type}' is not {nameof(RefundRequested)}.", out error);

        if (!Guid.TryParse(messageIdHeader, out var messageId) || messageId == Guid.Empty)
            return Fail("The MessageId header is missing or invalid.", out error);

        RefundRequested? payload;

        try
        {
            payload = JsonSerializer.Deserialize<RefundRequested>(body);
        }
        catch (JsonException)
        {
            return Fail("The payload is not valid JSON for the command.", out error);
        }

        if (payload is null)
            return Fail("The payload is empty.", out error);

        if (payload.MessageId != messageId)
            return Fail("The payload MessageId differs from the MessageId header.", out error);

        if (payload.RefundId == Guid.Empty)
            return Fail("RefundId is empty.", out error);

        if (payload.PaymentId == Guid.Empty)
            return Fail("PaymentId is empty.", out error);

        if (payload.OrderId <= 0)
            return Fail("OrderId is not positive.", out error);

        if (payload.Amount < 0.01m || payload.Amount > MaxAmount)
            return Fail("Amount is out of range.", out error);

        if (decimal.Round(payload.Amount, 2) != payload.Amount)
            return Fail("Amount has more than two decimals.", out error);

        if (payload.Currency is null || !CurrencyPattern().IsMatch(payload.Currency))
            return Fail("Currency is not a three-letter code.", out error);

        if (payload.RequestedAtUtc.Kind != DateTimeKind.Utc || payload.RequestedAtUtc == default)
            return Fail("RequestedAtUtc is not a UTC time.", out error);

        message = payload;
        error = null;
        return true;
    }

    private static bool Fail(string reason, out string? error)
    {
        error = reason;
        return false;
    }

    [GeneratedRegex("^[A-Za-z]{3}$")]
    private static partial Regex CurrencyPattern();
}
