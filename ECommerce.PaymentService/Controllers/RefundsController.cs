using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Security;
using ECommerce.PaymentService.Services;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.PaymentService.Controllers;

/// <summary>
/// Internal, read-only refund API (requires <c>X-Internal-Api-Key</c>) for
/// diagnostics and reconciliation. Refunds are requested only through the
/// <c>refund.requested</c> RabbitMQ command; there is no HTTP endpoint that
/// creates a refund.
/// </summary>
[ApiController]
[RequireInternalApiKey]
[Route("api/payments/{paymentId:guid}/refunds")]
public class RefundsController(IRefundService refundService) : ControllerBase
{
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
