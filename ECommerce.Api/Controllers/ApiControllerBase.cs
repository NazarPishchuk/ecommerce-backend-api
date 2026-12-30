using ECommerce.Api.ErrorHandling;
using ECommerce.Application.Results;
using Microsoft.AspNetCore.Mvc;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace ECommerce.Api.Controllers;

public abstract class ApiControllerBase : ControllerBase
{
    protected ActionResult MapError(Error error)
    {
        var statusCode = error.Type switch
        {
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            ErrorType.Validation => StatusCodes.Status400BadRequest,
            ErrorType.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorType.Forbidden => StatusCodes.Status403Forbidden,
            ErrorType.PayloadTooLarge => StatusCodes.Status413PayloadTooLarge,
            ErrorType.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError
        };

        var detail = error.Message;

        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            detail = GlobalExceptionHandler.GenericDetail;

            // The message is not logged: it can contain personal data, such
            // as an email address in an Identity error description.
            HttpContext.RequestServices
                .GetRequiredService<ILogger<ApiControllerBase>>()
                .LogError(
                    "Request failed with business error {ErrorCode} in {EndpointName}.",
                    error.Code,
                    HttpContext.GetEndpoint()?.DisplayName);
        }

        return Problem(
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["code"] = error.Code });
    }

    protected string CurrentUserId =>
        User.FindFirstValue(JwtRegisteredClaimNames.Sub)
        ?? throw new InvalidOperationException(
            "Authenticated user does not contain a 'sub' claim.");
}
