using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Security;
using ECommerce.FakePaymentProvider.Services;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.FakePaymentProvider.Controllers;

/// <summary>
/// Server-to-server session API for the merchant. The customer only ever
/// sees the checkout page of the created session.
/// </summary>
[ApiController]
[RequireMerchantApiKey]
[Route("api/payments")]
public class PaymentsController(
    IPaymentSessionService paymentSessionService) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<CreatePaymentSessionResultDto>> CreatePayment(
        [FromBody] CreatePaymentSessionDto dto,
        CancellationToken cancellationToken)
    {
        var result = await paymentSessionService.CreateSessionAsync(
            dto,
            cancellationToken);

        return result.Status switch
        {
            SessionCreationStatus.Created =>
                Created(result.Session!.PaymentUrl, result.Session),

            SessionCreationStatus.Existing =>
                Ok(result.Session),

            SessionCreationStatus.Expired =>
                Conflict(new ProviderError(
                    ProviderErrorCodes.SessionExpired,
                    "The payment deadline has passed; no session was created.")),

            SessionCreationStatus.ParametersMismatch =>
                Conflict(new ProviderError(
                    ProviderErrorCodes.ParametersMismatch,
                    "PaymentId already exists with another amount, currency or deadline.")),

            _ => throw new InvalidOperationException(
                "Unknown session creation result.")
        };
    }
}
