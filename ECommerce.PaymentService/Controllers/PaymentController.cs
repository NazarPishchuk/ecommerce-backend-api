using ECommerce.Contracts.Payments;
using ECommerce.PaymentService.Configuration;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ECommerce.PaymentService.Controllers;

[ApiController]
[Route("api/payments")]
public class PaymentController(
    IPaymentService paymentService,
    PaymentWebhookService webhookService,
    IOptions<FakePaymentProviderOptions> options,
    IConfiguration configuration) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    [HttpPost]
    public async Task<IActionResult> CreatePayment(
    [FromBody] CreatePaymentDto dto,
    CancellationToken cancellationToken)
    {
        if (!HasValidInternalApiKey())
            return Unauthorized();

        var result = await paymentService.CreatePaymentAsync(
            dto.PaymentId,
            dto.OrderId,
            dto.Amount,
            dto.Currency,
            dto.ExpiresAtUtc,
            cancellationToken);

        return result.Status switch
        {
            PaymentCreationStatus.Created =>
                CreatedAtAction(
                    nameof(GetPayment),
                    new { id = result.Payment!.PaymentId },
                    result.Payment),

            PaymentCreationStatus.Existing =>
                Ok(result.Payment),

            PaymentCreationStatus.ParametersMismatch =>
                Conflict(new PaymentApiError(
                    PaymentApiErrorCodes.ParametersMismatch,
                    "A payment with this id exists with another order, amount or currency.")),

            PaymentCreationStatus.OrderHasAnotherActivePayment =>
                Conflict(new PaymentApiError(
                    PaymentApiErrorCodes.OrderHasAnotherActivePayment,
                    "Another payment of this order is pending or has succeeded.")),

            PaymentCreationStatus.Expired =>
                Conflict(new PaymentApiError(
                    PaymentApiErrorCodes.Expired,
                    "The payment deadline has passed. No payment session is available.")),

            _ => throw new InvalidOperationException(
                "Unknown payment creation result.")
        };
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<GetPaymentDto>> GetPayment(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!HasValidInternalApiKey())
            return Unauthorized();

        var payment = await paymentService.GetPaymentAsync(
            id,
            cancellationToken);

        if (payment is null)
            return NotFound();

        return Ok(payment);
    }

    [HttpPost("webhook")]
    [RequestSizeLimit(16_384)]
    public async Task<IActionResult> HandleWebhookAsync(
        CancellationToken cancellationToken)
    {
        if (!Request.Headers.TryGetValue(
                "X-FakeProvider-Signature",
                out var signatureHeaders) ||
            signatureHeaders.Count != 1)
        {
            return Unauthorized();
        }

        var signature = signatureHeaders[0];

        if (string.IsNullOrWhiteSpace(signature) || signature.Length != 64)
            return Unauthorized();

        byte[] receivedSignature;

        try
        {
            receivedSignature = Convert.FromHexString(signature);
        }
        catch (FormatException)
        {
            return Unauthorized();
        }

        using var bodyStream = new MemoryStream();

        await Request.Body.CopyToAsync(
            bodyStream,
            cancellationToken);

        var body = bodyStream.ToArray();

        var expectedSignature = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(options.Value.WebhookSecret),
            body);

        if (!CryptographicOperations.FixedTimeEquals(
                expectedSignature,
                receivedSignature))
        {
            return Unauthorized();
        }

        PaymentWebhookDto? dto;

        try
        {
            dto = JsonSerializer.Deserialize<PaymentWebhookDto>(
                body,
                JsonOptions);
        }
        catch (JsonException)
        {
            return BadRequest(new
            {
                Error = "Invalid webhook JSON."
            });
        }

        if (dto is null)
        {
            return BadRequest(new
            {
                Error = "Webhook payload is required."
            });
        }

        var result = await webhookService.HandleAsync(
            dto,
            cancellationToken);

        return result switch
        {
            PaymentWebhookResult.Processed
                or PaymentWebhookResult.AlreadyProcessed =>
                NoContent(),

            PaymentWebhookResult.InvalidPayload =>
                BadRequest(new
                {
                    Error = "Invalid webhook payload."
                }),

            PaymentWebhookResult.NotFound =>
                NotFound(new
                {
                    Error = "Payment was not found."
                }),

            PaymentWebhookResult.Conflict =>
                Conflict(new
                {
                    Error = "Webhook does not match the payment or its final state."
                }),

            _ => throw new InvalidOperationException(
                "Unknown webhook processing result.")
        };
    }

    private bool HasValidInternalApiKey()
    {
        if (!Request.Headers.TryGetValue("X-Internal-Api-Key", out var values) ||
            values.Count != 1 ||
            string.IsNullOrEmpty(values[0]))
        {
            return false;
        }

        var expectedKey = configuration["PaymentService:InternalApiKey"];
        if (string.IsNullOrEmpty(expectedKey))
            return false;

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey));
        var receivedHash = SHA256.HashData(Encoding.UTF8.GetBytes(values[0]!));

        return CryptographicOperations.FixedTimeEquals(
            expectedHash,
            receivedHash);
    }
}
