using ECommerce.Application.Authorization;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Products;
using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.Api.Controllers;

[Route("api/admin/products")]
[Authorize(Roles = AppRoles.Admin)]
[ApiController]
public class AdminProductsController(IProductService productService) : ApiControllerBase
{
    /// <summary>Every product, also those the public catalog hides.</summary>
    [HttpGet]
    public async Task<ActionResult<PagedResult<GetAdminProductListDto>>> GetAllAsync(
        [FromQuery] GetAdminProductsQuery query,
        CancellationToken cancellationToken)
    {
        var result = await productService.GetAllForAdminAsync(query, cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<GetAdminProductDto>> GetByIdAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var result = await productService.GetByIdForAdminAsync(id, cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }
}
