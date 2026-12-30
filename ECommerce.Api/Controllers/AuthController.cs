using ECommerce.Api.ErrorHandling;
using ECommerce.Api.RateLimiting;
using ECommerce.Application.Authentication;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ECommerce.Api.Controllers;

[Route("api/auth")]
[ApiController]
public sealed class AuthController(
    IAuthService authService,
    IHostEnvironment environment) : ApiControllerBase
{
    private const string RefreshTokenCookie = "refresh_token";

    [HttpPost("register")]
    [EnableRateLimiting(RateLimitPolicies.Register)]
    [ProducesResponseType(typeof(RegisterResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<RegisterResponse>> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.RegisterAsync(request, cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return StatusCode(
            StatusCodes.Status201Created,
            result.Value);
    }

    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<ActionResult<LoginResponse>> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.LoginAsync(
            request,
            Request.Cookies[RefreshTokenCookie],
            cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return SignedIn(result.Value!);
    }

    [HttpPost("demo-login")]
    [DemoModeOnly]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<ActionResult<LoginResponse>> DemoLogin(DemoLoginRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.DemoLoginAsync(
            request,
            Request.Cookies[RefreshTokenCookie],
            cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return SignedIn(result.Value!);
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<LoginResponse>> Refresh(CancellationToken cancellationToken)
    {
        var result = await authService.RefreshAsync(
            Request.Cookies[RefreshTokenCookie],
            cancellationToken);

        if (result.IsFailure)
        {
            // Only an unusable token gets here. After an exception the cookie
            // stays, so a short outage does not sign anybody out.
            DeleteRefreshTokenCookie();

            return MapError(result.Error!);
        }

        return SignedIn(result.Value!);
    }

    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout()
    {
        await authService.LogoutAsync(Request.Cookies[RefreshTokenCookie]);

        DeleteRefreshTokenCookie();

        return NoContent();
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<CurrentUserDto>> Me()
    {
        var result = await authService.GetCurrentUserAsync(CurrentUserId);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(result.Value);
    }

    // POST, because mail scanners open the links of an email.
    [HttpPost("confirm-email")]
    public async Task<IActionResult> ConfirmEmail(ConfirmEmailRequest request)
    {
        var result = await authService.ConfirmEmailAsync(request.UserId, request.Token);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Ok(new { Message = "Email confirmed successfully." });
    }

    [HttpPost("resend-confirmation-email")]
    [EnableRateLimiting(RateLimitPolicies.ResendConfirmation)]
    public async Task<IActionResult> ResendConfirmationEmail(ResendConfirmationEmailRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.ResendEmailAsync(request.Email, cancellationToken);

        if (result.IsFailure)
        {
            return MapError(result.Error!);
        }

        return Accepted(new
        {
            Message = "Confirmation email will be sent."
        });
    }

    private OkObjectResult SignedIn(AuthSession session)
    {
        Response.Cookies.Append(
            RefreshTokenCookie,
            session.RefreshToken,
            RefreshTokenCookieOptions(session.ExpiresAtUtc));

        return Ok(session.Response);
    }

    private void DeleteRefreshTokenCookie() =>
        Response.Cookies.Delete(RefreshTokenCookie, RefreshTokenCookieOptions());

    private CookieOptions RefreshTokenCookieOptions(DateTimeOffset? expires = null) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = !environment.IsDevelopment(),
        Path = "/api/auth",
        Expires = expires
    };
}
