using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace ECommerce.Api.RateLimiting;

/// <summary>
/// In-memory request limits of this API instance.
/// </summary>
/// <remarks>
/// Clients are identified by <see cref="ConnectionInfo.RemoteIpAddress"/>;
/// X-Forwarded-For is ignored, because any client can send it. Behind a
/// reverse proxy every client therefore shares the proxy's address. Such a
/// deployment must set the exact KnownProxies or KnownIPNetworks of
/// ForwardedHeadersOptions and run UseForwardedHeaders before the limiter.
/// </remarks>
public static class RateLimitingExtensions
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static IServiceCollection AddApiRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services
            .AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = WriteRejectionAsync;
        });

        services
            .AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitingOptions>>((limiter, options) =>
            {
                var limits = options.Value;

                limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
                    context => FixedWindow(UserOrIpKey(context), limits.GlobalPerMinute));

                // The middleware keeps the partitions of each policy apart,
                // so equal keys do not share a counter between policies.
                limiter.AddPolicy(RateLimitPolicies.Login,
                    context => FixedWindow(IpKey(context), limits.LoginPerMinute));
                limiter.AddPolicy(RateLimitPolicies.Register,
                    context => FixedWindow(IpKey(context), limits.RegisterPerMinute));
                limiter.AddPolicy(RateLimitPolicies.ResendConfirmation,
                    context => FixedWindow(IpKey(context), limits.ResendConfirmationPerMinute));
                limiter.AddPolicy(RateLimitPolicies.Checkout,
                    context => FixedWindow(UserOrIpKey(context), limits.CheckoutPerMinute));
                limiter.AddPolicy(RateLimitPolicies.Payment,
                    context => FixedWindow(UserOrIpKey(context), limits.PaymentPerMinute));
                limiter.AddPolicy(RateLimitPolicies.ImageUpload,
                    context => FixedWindow(UserOrIpKey(context), limits.ImageUploadPerMinute));
            });

        return services;
    }

    private static RateLimitPartition<string> FixedWindow(string key, int permitLimit) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = Window,
            QueueLimit = 0,
            AutoReplenishment = true
        });

    private static string UserOrIpKey(HttpContext context)
    {
        var userId = context.User.Identity?.IsAuthenticated == true
            ? context.User.FindFirstValue(JwtRegisteredClaimNames.Sub)
            : null;

        return userId is null ? IpKey(context) : $"user:{userId}";
    }

    // Requests without an address share one partition instead of being unlimited.
    private static string IpKey(HttpContext context) =>
        $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

    private static async ValueTask WriteRejectionAsync(
        OnRejectedContext context,
        CancellationToken cancellationToken)
    {
        var httpContext = context.HttpContext;

        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            httpContext.Response.Headers.RetryAfter =
                Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        await httpContext.RequestServices
            .GetRequiredService<IProblemDetailsService>()
            .TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails =
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too Many Requests",
                    Detail = "Too many requests. Please try again later.",
                    Extensions = { ["code"] = "RateLimit.Exceeded" }
                }
            });
    }
}
