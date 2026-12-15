using System.Net;
using System.Text.Json;

namespace ECommerce.PaymentService.Providers;

public class FakePaymentProvider(
    HttpClient httpClient,
    ILogger<FakePaymentProvider> logger) : IPaymentProvider
{
    // Error codes of the provider's API (an external contract).
    private const string SessionExpiredCode = "Session.Expired";
    private const string ParametersMismatchCode = "Session.ParametersMismatch";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<PaymentProviderResult> CreatePaymentAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        var request = new
        {
            PaymentId = paymentId,
            Amount = amount,
            Currency = currency,
            ExpiresAtUtc = expiresAtUtc
        };

        using var response = await httpClient.PostAsJsonAsync(
            "api/payments",
            request,
            JsonOptions,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var error = await TryReadErrorAsync(response, cancellationToken);

            if (error?.Code == SessionExpiredCode)
                return new PaymentProviderResult.SessionExpired();

            if (error?.Code == ParametersMismatchCode)
            {
                // Payment parameters never change, so the provider holding
                // the same id with other values is an inconsistency.
                logger.LogError(
                    "Payment provider holds payment {PaymentId} with other parameters.",
                    paymentId);
            }
        }

        // Anything else that is not a success is thrown: the caller cannot
        // tell whether a session exists.
        response.EnsureSuccessStatusCode();

        var session = await response.Content
            .ReadFromJsonAsync<SessionResponse>(
                JsonOptions,
                cancellationToken);

        if (session is null ||
            string.IsNullOrWhiteSpace(session.ProviderPaymentId) ||
            string.IsNullOrWhiteSpace(session.PaymentUrl))
        {
            throw new InvalidOperationException(
                "Payment provider returned an incomplete session.");
        }

        return new PaymentProviderResult.SessionCreated(
            session.ProviderPaymentId,
            session.PaymentUrl);
    }

    private static async Task<ErrorResponse?> TryReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<ErrorResponse>(
                JsonOptions,
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed record SessionResponse(
        string? ProviderPaymentId,
        string? PaymentUrl);

    private sealed record ErrorResponse(
        string? Code,
        string? Error);
}
