using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ECommerce.PaymentService.Security;

/// <summary>
/// Internal API key of PaymentService (<c>PaymentService:InternalApiKey</c>),
/// sent by internal callers in <c>X-Internal-Api-Key</c>. Compared through
/// SHA-256 hashes in constant time.
/// </summary>
public static class InternalApiKey
{
    public const string HeaderName = "X-Internal-Api-Key";

    public const string ConfigurationKey = "PaymentService:InternalApiKey";

    public static bool IsValid(HttpRequest request, IConfiguration configuration)
    {
        if (!request.Headers.TryGetValue(HeaderName, out var values) ||
            values.Count != 1 ||
            string.IsNullOrEmpty(values[0]))
        {
            return false;
        }

        var expectedKey = configuration[ConfigurationKey];
        if (string.IsNullOrEmpty(expectedKey))
            return false;

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey));
        var receivedHash = SHA256.HashData(Encoding.UTF8.GetBytes(values[0]!));

        return CryptographicOperations.FixedTimeEquals(
            expectedHash,
            receivedHash);
    }
}

/// <summary>
/// Requires the internal API key before model binding, so an unauthenticated
/// request gets <c>401</c> and is never processed.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireInternalApiKeyAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var configuration = context.HttpContext.RequestServices
            .GetRequiredService<IConfiguration>();

        if (!InternalApiKey.IsValid(context.HttpContext.Request, configuration))
            context.Result = new UnauthorizedResult();
    }
}
