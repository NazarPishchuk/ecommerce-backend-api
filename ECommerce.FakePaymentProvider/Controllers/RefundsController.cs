using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Security;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.FakePaymentProvider.Controllers;

/// <summary>
/// Server-to-server refund API for the merchant. Refunds are decided
/// synchronously and idempotently by the merchant's refund id.
/// </summary>
[ApiController]
[RequireMerchantApiKey]
[Route("api/payments/{providerPaymentId}/refunds")]
public class RefundsController(IPaymentSessionStore sessionStore) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<RefundResultDto>> CreateRefund(
        string providerPaymentId,
        [FromBody] CreateRefundDto dto,
        CancellationToken cancellationToken)
    {
        var outcome = await sessionStore.RequestRefundAsync(
            providerPaymentId,
            dto.RefundId,
            dto.Amount,
            dto.Currency.ToUpperInvariant(),
            cancellationToken);

        return outcome.Status switch
        {
            RefundRequestStatus.Created =>
                StatusCode(
                    StatusCodes.Status201Created,
                    RefundResultDto.From(outcome.Refund!)),

            RefundRequestStatus.Existing =>
                Ok(RefundResultDto.From(outcome.Refund!)),

            RefundRequestStatus.PaymentNotFound =>
                NotFound(new ProviderError(
                    ProviderErrorCodes.PaymentNotFound,
                    "No payment exists with this provider payment id.")),

            RefundRequestStatus.ParametersMismatch =>
                Conflict(new ProviderError(
                    ProviderErrorCodes.RefundParametersMismatch,
                    "RefundId already exists with another payment, amount or currency.")),

            _ => throw new InvalidOperationException(
                "Unknown refund request result.")
        };
    }
}
