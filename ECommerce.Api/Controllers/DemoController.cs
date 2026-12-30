using ECommerce.Application.DTOs.Demo;
using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ECommerce.Api.Controllers;

[Route("api/demo")]
[ApiController]
public sealed class DemoController(IDemoMode demoMode) : ApiControllerBase
{
    /// <summary>Tells the storefront whether to offer the demo sign-in.</summary>
    [HttpGet]
    public ActionResult<DemoStatusDto> Get() => Ok(new DemoStatusDto(demoMode.IsEnabled));
}
