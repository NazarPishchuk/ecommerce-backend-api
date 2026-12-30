using System.Net;
using System.Text.Json;
using ECommerce.PaymentService.Configuration;
using Microsoft.Extensions.Options;

namespace ECommerce.PaymentService.Providers;

public class FakePaymentProvider(
    HttpClient httpClient,
    IOptions<FakePaymentProviderOptions> options,
    ILogger<FakePaymentProvider> logger) : IPaymentProvider
{
    public const string ApiKeyHeader = "X-Internal-Api-Key";

    // Error codes and values of the provider's API (an external contract).
    private const string SessionExpiredCode = "Session.Expired";
    private const string ParametersMismatchCode = "Session.ParametersMismatch";
    private const string RefundParametersMismatchCode = "Refund.ParametersMismatch";
    private const string RefundSucceededStatus = "Succeeded";
    private const string RefundFailedStatus = "Failed";

    // Column sizes of the stored refund.
    private const int MaxProviderRefundIdLength = 200;
    private const int MaxFailureCodeLength = 100;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<PaymentProviderResult> CreatePaymentAsync(
        Guid paymentId,
        decimal amount,
        string currency,
        DateTimeOffset expiresAtUtc,
        string returnUrl,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "api/payments")
        {
            Content = JsonContent.Create(
                new
                {
                    PaymentId = paymentId,
                    Amount = amount,
                    Currency = currency,
                    ExpiresAtUtc = expiresAtUtc,
                    ReturnUrl = returnUrl
                },
                options: JsonOptions)
        };

        request.Headers.Add(ApiKeyHeader, options.Value.ApiKey);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        ThrowIfApiKeyRejected(response);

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

    public async Task<PaymentProviderRefundResult> RefundAsync(
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"api/payments/{Uri.EscapeDataString(providerPaymentId)}/refunds")
        {
            Content = JsonContent.Create(
                new
                {
                    RefundId = refundId,
                    Amount = amount,
                    Currency = currency
                },
                options: JsonOptions)
        };

        request.Headers.Add(ApiKeyHeader, options.Value.ApiKey);

        using var response = await httpClient.SendAsync(
            request,
            cancellationToken);

        ThrowIfApiKeyRejected(response);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var error = await TryReadErrorAsync(response, cancellationToken);

            if (error?.Code == RefundParametersMismatchCode)
            {
                throw new PaymentProviderProtocolException(
                    $"Payment provider holds refund '{refundId}' with other parameters.");
            }
        }

        // Anything else that is not a success (404 after a provider restart,
        // 5xx, ...) is a transport failure: the refund may or may not exist.
        response.EnsureSuccessStatusCode();

        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            throw new PaymentProviderProtocolException(
                $"Payment provider answered a refund with unexpected status {(int)response.StatusCode}.");
        }

        RefundResponse? body;

        try
        {
            body = await response.Content.ReadFromJsonAsync<RefundResponse>(
                JsonOptions,
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            throw new PaymentProviderProtocolException(
                "Payment provider returned an unreadable refund.");
        }

        return ToRefundResult(body, providerPaymentId, refundId, amount, currency);
    }

    /// <summary>
    /// Trusts the answer only if it describes exactly the requested refund
    /// of the requested payment and has a complete final outcome.
    /// </summary>
    private static PaymentProviderRefundResult ToRefundResult(
        RefundResponse? body,
        string providerPaymentId,
        Guid refundId,
        decimal amount,
        string currency)
    {
        if (body is null)
        {
            throw new PaymentProviderProtocolException(
                "Payment provider returned an empty refund.");
        }

        if (body.RefundId != refundId ||
            !string.Equals(body.ProviderPaymentId, providerPaymentId, StringComparison.Ordinal) ||
            body.Amount != amount ||
            !string.Equals(body.Currency, currency, StringComparison.Ordinal))
        {
            throw new PaymentProviderProtocolException(
                $"Payment provider returned a refund that does not match refund '{refundId}'.");
        }

        if (body.ProviderRefundId is { Length: > MaxProviderRefundIdLength })
        {
            throw new PaymentProviderProtocolException(
                "Payment provider returned an invalid provider refund id.");
        }

        switch (body.Status)
        {
            case RefundSucceededStatus
                when !string.IsNullOrWhiteSpace(body.ProviderRefundId) &&
                     body.FailureCode is null:
                return new PaymentProviderRefundResult.Succeeded(body.ProviderRefundId);

            case RefundFailedStatus
                when !string.IsNullOrWhiteSpace(body.FailureCode) &&
                     body.FailureCode.Length <= MaxFailureCodeLength:
                return new PaymentProviderRefundResult.Failed(
                    body.FailureCode,
                    string.IsNullOrWhiteSpace(body.ProviderRefundId)
                        ? null
                        : body.ProviderRefundId);

            default:
                throw new PaymentProviderProtocolException(
                    $"Payment provider returned refund '{refundId}' without a valid final status.");
        }
    }

    private static void ThrowIfApiKeyRejected(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new PaymentProviderProtocolException(
                $"Payment provider rejected the merchant API key ({(int)response.StatusCode}).");
        }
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

    private sealed record RefundResponse(
        Guid? RefundId,
        string? ProviderPaymentId,
        string? ProviderRefundId,
        decimal? Amount,
        string? Currency,
        string? Status,
        string? FailureCode);

    private sealed record ErrorResponse(
        string? Code,
        string? Error);
}
