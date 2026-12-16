using ECommerce.Contracts.Payments;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Security;
using ECommerce.PaymentService.Services;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.PaymentService.Controllers;

/// <summary>
/// Internal refund API (requires <c>X-Internal-Api-Key</c>). A new refund
/// is answered with <c>201</c>, an existing one with <c>200</c>; the body
/// always carries the stored status, which may still be <c>Pending</c>.
/// </summary>
[ApiController]
[RequireInternalApiKey]
[Route("api/payments/{paymentId:guid}/refunds")]
public class RefundsController(IRefundService refundService) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<RefundDto>> CreateRefund(
        Guid paymentId,
        [FromBody] CreateRefundDto dto,
        CancellationToken cancellationToken)
    {
        var result = await refundService.RequestRefundAsync(
            paymentId,
            dto.RefundId,
            dto.Amount,
            dto.Currency,
            cancellationToken);

        return result.Status switch
        {
            RefundRequestStatus.Created =>
                CreatedAtAction(
                    nameof(GetRefund),
                    new { paymentId, refundId = result.Refund!.RefundId },
                    result.Refund),

            RefundRequestStatus.Existing =>
                Ok(result.Refund),

            RefundRequestStatus.PaymentNotFound =>
                NotFound(new PaymentApiError(
                    RefundApiErrorCodes.PaymentNotFound,
                    "Payment was not found.")),

            RefundRequestStatus.ParametersMismatch =>
                Conflict(new PaymentApiError(
                    RefundApiErrorCodes.ParametersMismatch,
                    "A refund with this id exists with another payment, amount or currency.")),

            RefundRequestStatus.PaymentNotRefundable =>
                Conflict(new PaymentApiError(
                    RefundApiErrorCodes.PaymentNotRefundable,
                    "Only a succeeded payment can be refunded.")),

            RefundRequestStatus.CurrencyMismatch =>
                Conflict(new PaymentApiError(
                    RefundApiErrorCodes.CurrencyMismatch,
                    "The refund currency differs from the payment currency.")),

            RefundRequestStatus.ExceedsRefundableAmount =>
                Conflict(new PaymentApiError(
                    RefundApiErrorCodes.ExceedsRefundableAmount,
                    "Pending and succeeded refunds would exceed the paid amount.")),

            _ => throw new InvalidOperationException(
                "Unknown refund request result.")
        };
    }

    [HttpGet("{refundId:guid}")]
    public async Task<ActionResult<RefundDto>> GetRefund(
        Guid paymentId,
        Guid refundId,
        CancellationToken cancellationToken)
    {
        var refund = await refundService.GetRefundAsync(
            paymentId,
            refundId,
            cancellationToken);

        if (refund is null)
            return NotFound();

        return Ok(refund);
    }
}
