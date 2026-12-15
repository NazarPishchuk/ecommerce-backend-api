using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;
using ECommerce.Contracts.Payments;
using Microsoft.Extensions.Logging;

namespace ECommerce.Infrastructure.Payments;

/// <summary>
/// HTTP client of PaymentService. Only a recognised answer about the
/// requested payment id is a business result; every other outcome
/// (timeout, network error, unexpected status code or body) is a
/// <see cref="PaymentGatewayResult.TransportFailure"/>, because the attempt
/// may still have been created.
/// </summary>
public sealed class PaymentServiceClient(
    HttpClient httpClient,
    ILogger<PaymentServiceClient> logger) : IPaymentGateway
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<PaymentGatewayResult> CreatePaymentAsync(
        PaymentGatewayRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                "api/payments",
                new
                {
                    request.PaymentId,
                    request.OrderId,
                    request.Amount,
                    request.Currency,
                    request.ExpiresAtUtc
                },
                JsonOptions,
                cancellationToken);

            return await ClassifyAsync(
                response,
                request,
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            return TransportFailure(request, "Request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return TransportFailure(
                request,
                $"Network error: {exception.HttpRequestError}.");
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            return TransportFailure(request, "Response body is not valid JSON.");
        }
    }

    private async Task<PaymentGatewayResult> ClassifyAsync(
        HttpResponseMessage response,
        PaymentGatewayRequest request,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            var payment = await response.Content
                .ReadFromJsonAsync<PaymentResponse>(
                    JsonOptions,
                    cancellationToken);

            if (payment is null || payment.PaymentId != request.PaymentId)
            {
                return TransportFailure(
                    request,
                    "Response does not describe the requested payment.");
            }

            return payment.Status switch
            {
                "Pending" when !string.IsNullOrWhiteSpace(payment.PaymentUrl) =>
                    new PaymentGatewayResult.Pending(
                        payment.PaymentId,
                        payment.PaymentUrl),

                "Succeeded" =>
                    new PaymentGatewayResult.AttemptSucceeded(payment.PaymentId),

                "Failed" =>
                    new PaymentGatewayResult.AttemptFailed(payment.PaymentId),

                _ => TransportFailure(
                    request,
                    $"Unexpected payment status '{payment.Status}'.")
            };
        }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var error = await TryReadErrorAsync(response, cancellationToken);

            if (error?.Code == PaymentApiErrorCodes.Expired)
            {
                logger.LogInformation(
                    "PaymentService reported payment {PaymentId} of order {OrderId} as expired at {ExpiresAtUtc}.",
                    request.PaymentId,
                    request.OrderId,
                    request.ExpiresAtUtc);

                return new PaymentGatewayResult.Expired();
            }

            if (error?.Code is PaymentApiErrorCodes.ParametersMismatch
                or PaymentApiErrorCodes.OrderHasAnotherActivePayment)
            {
                logger.LogError(
                    "PaymentService rejected payment {PaymentId} of order {OrderId} with {ErrorCode}.",
                    request.PaymentId,
                    request.OrderId,
                    error.Code);

                return new PaymentGatewayResult.Rejected(error.Code);
            }
        }

        return TransportFailure(
            request,
            $"Unexpected HTTP status {(int)response.StatusCode}.");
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

    private PaymentGatewayResult TransportFailure(
        PaymentGatewayRequest request,
        string reason)
    {
        logger.LogWarning(
            "Result of creating payment {PaymentId} for order {OrderId} is unknown: {Reason}",
            request.PaymentId,
            request.OrderId,
            reason);

        return new PaymentGatewayResult.TransportFailure(reason);
    }

    private sealed record PaymentResponse(
        Guid PaymentId,
        string? Status,
        string? PaymentUrl);

    private sealed record ErrorResponse(
        string? Code,
        string? Error);
}
