using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ECommerce.Api.ErrorHandling;

/// <summary>
/// Answers 404 outside demo mode. Runs before model binding, so an invalid
/// body gets the same answer.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DemoModeOnlyAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var demoMode = context.HttpContext.RequestServices.GetRequiredService<IDemoMode>();

        if (!demoMode.IsEnabled)
            context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
