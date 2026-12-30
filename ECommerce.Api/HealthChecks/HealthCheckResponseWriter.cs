using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ECommerce.Api.HealthChecks;

/// <summary>
/// Writes only statuses and check names. Descriptions, data and exceptions
/// of a report can name internal hosts, so they never reach the client.
/// </summary>
public static class HealthCheckResponseWriter
{
    public static Task WriteStatusAsync(HttpContext context, HealthReport report) =>
        context.Response.WriteAsJsonAsync(
            new { Status = report.Status.ToString() },
            context.RequestAborted);

    public static Task WriteStatusWithChecksAsync(HttpContext context, HealthReport report) =>
        context.Response.WriteAsJsonAsync(
            new
            {
                Status = report.Status.ToString(),
                Checks = report.Entries.ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.Status.ToString())
            },
            context.RequestAborted);
}
