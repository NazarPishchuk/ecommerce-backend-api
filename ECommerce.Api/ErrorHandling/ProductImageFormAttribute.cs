using ECommerce.Application.Products;
using ECommerce.Application.Results;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace ECommerce.Api.ErrorHandling;

/// <summary>
/// Reads the multipart form of an image upload before model binding, which
/// would answer a body over the request size limit or a malformed form with a
/// validation problem without an error code. Model binding reuses the form.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ProductImageFormAttribute : Attribute, IAsyncResourceFilter, IApiRequestMetadataProvider
{
    /// <summary>The content type in the OpenAPI document; it restricts no request.</summary>
    public void SetContentTypes(MediaTypeCollection contentTypes)
    {
        contentTypes.Clear();
        contentTypes.Add("multipart/form-data");
    }

    public async Task OnResourceExecutionAsync(
        ResourceExecutingContext context,
        ResourceExecutionDelegate next)
    {
        var error = await ReadFormAsync(context.HttpContext);

        if (error is null)
        {
            await next();
            return;
        }

        var problem = context.HttpContext.RequestServices
            .GetRequiredService<ProblemDetailsFactory>()
            .CreateProblemDetails(
                context.HttpContext,
                error.Type == ErrorType.PayloadTooLarge
                    ? StatusCodes.Status413PayloadTooLarge
                    : StatusCodes.Status400BadRequest,
                detail: error.Message);
        problem.Extensions["code"] = error.Code;

        context.Result = new ObjectResult(problem) { StatusCode = problem.Status };
    }

    private static async Task<Error?> ReadFormAsync(HttpContext httpContext)
    {
        if (!httpContext.Request.HasFormContentType)
            return ProductImageRules.InvalidImage;

        try
        {
            await httpContext.Request.ReadFormAsync(httpContext.RequestAborted);
            return null;
        }
        catch (BadHttpRequestException exception)
            when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ProductImageRules.TooLarge;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return ProductImageRules.InvalidImage;
        }
    }
}
