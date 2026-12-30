namespace ECommerce.Api.Cors;

/// <summary>
/// Cross-origin access for the browser frontend. Only the origins listed in
/// Cors:AllowedOrigins are allowed; an empty list denies all of them.
/// </summary>
public static class CorsExtensions
{
    public const string FrontendPolicy = "Frontend";

    private const string OriginsKey = "Cors:AllowedOrigins";

    public static IServiceCollection AddApiCors(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var origins = ReadAllowedOrigins(configuration.GetSection(OriginsKey));

        // No AllowCredentials: clients send a bearer token. The refresh token
        // cookie works only where the store and the API share one origin.
        return services.AddCors(options => options.AddPolicy(FrontendPolicy, policy => policy
            .WithOrigins(origins)
            .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
            .WithHeaders("Authorization", "Content-Type")
            .WithExposedHeaders("Retry-After")));
    }

    private static string[] ReadAllowedOrigins(IConfigurationSection section)
    {
        // Binding would silently ignore a single value without an index.
        if (!string.IsNullOrEmpty(section.Value))
        {
            throw new InvalidOperationException(
                $"{OriginsKey} must be a list, for example Cors__AllowedOrigins__0.");
        }

        var origins = section.Get<string[]>() ?? [];

        foreach (var origin in origins)
        {
            if (!IsValidOrigin(origin))
            {
                throw new InvalidOperationException(
                    $"{OriginsKey} contains an invalid origin '{origin}'. " +
                    "Use scheme://host[:port] without a path, trailing slash, default port or wildcard.");
            }
        }

        return origins;
    }

    // Browsers send exactly scheme://host[:port], so any other form would
    // never match a request.
    private static bool IsValidOrigin(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        !origin.Contains('*') &&
        origin.Equals($"{uri.Scheme}://{uri.Authority}", StringComparison.OrdinalIgnoreCase);
}
