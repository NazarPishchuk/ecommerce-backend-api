using ECommerce.Api.RateLimiting;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Common;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;


namespace ECommerce.Api.Controllers.Orders;

[Route("api/orders")]
[Authorize]
[ApiController]
public class OrdersController(
    IOrderService orderService,
    IOrderPaymentService orderPaymentService) : ApiControllerBase
{
    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.Checkout)]
    [Authorize(Roles = AppRoles.Customer)]
    [ProducesResponseType(typeof(GetOrderDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<GetOrderDto>> CreateOrderAsync(
        CancellationToken cancellationToken)
    {
        var result = await orderService.CheckoutAsync(
            CurrentUserId, 
            cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return CreatedAtRoute(
            nameof(GetMineByIdAsync),
            new { id = result.Value!.Id },
            result.Value);
    }

    [HttpGet]
    [Authorize(Roles = AppRoles.Customer)]
    public async Task<ActionResult<PagedResult<GetOrderListDto>>> GetMineAsync(
    [FromQuery] PageQuery query,
    CancellationToken cancellationToken)
    {
        var result = await orderService.GetMineAsync(
            CurrentUserId,
            query,
            cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }

    [HttpGet("{id:int}", Name = nameof(GetMineByIdAsync))]
    [Authorize(Roles = AppRoles.Customer)]
    public async Task<ActionResult<GetOrderDto>> GetMineByIdAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var result = await orderService.GetMineByIdAsync(
            id,
            CurrentUserId,
            cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }

    [HttpPatch("{id:int}/cancel")]
    [Authorize(Roles = AppRoles.Customer)]
    public async Task<IActionResult> CancelAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var result = await orderService.CancelAsync(
            id,
            CurrentUserId,
            cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return NoContent();
    }

    [HttpPost("{id:int}/pay")]
    [EnableRateLimiting(RateLimitPolicies.Payment)]
    [Authorize(Roles = AppRoles.Customer)]
    public async Task<IActionResult> Pay(
    int id,
    CancellationToken cancellationToken)
    {
        var result = await orderPaymentService.CreatePaymentAsync(
            id,
            CurrentUserId,
            cancellationToken);

        if (result.IsFailure)
            return MapError(result.Error!);

        return Ok(result.Value);
    }
}
