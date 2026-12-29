using Microsoft.AspNetCore.Diagnostics;

namespace ECommerce.Api.ErrorHandling;

/// <summary>
/// Logs an unexpected exception once and answers with a generic 500.
/// Requests cancelled by the client do not get here: the exception handler
/// middleware ends them itself with 499.
/// </summary>
public sealed class GlobalExceptionHandler(
    ILogger<GlobalExceptionHandler> logger,
    IProblemDetailsService problemDetailsService) : IExceptionHandler
{
    public const string GenericDetail =
        "An unexpected error occurred. Please try again later.";

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        logger.LogError(
            exception,
            "Unhandled exception while processing {RequestMethod} {RequestPath}.",
            httpContext.Request.Method,
            httpContext.Request.Path);

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

        await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails =
            {
                Status = StatusCodes.Status500InternalServerError,
                Detail = GenericDetail
            }
        });

        // Always handled, even when the client accepts no JSON and the body
        // stays empty: otherwise the middleware logs the exception again.
        return true;
    }
}
