using System.Security.Cryptography;
using System.Text;
using ECommerce.FakePaymentProvider.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace ECommerce.FakePaymentProvider.Security;

/// <summary>
/// Requires the merchant API key in <c>X-Internal-Api-Key</c> (the same
/// scheme PaymentService uses for its own internal API). Runs before model
/// binding, so an unauthenticated request gets <c>401</c> and is never
/// processed. Applied only to server-to-server endpoints; the checkout page
/// stays public.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireMerchantApiKeyAttribute : Attribute, IAuthorizationFilter
{
    public const string HeaderName = "X-Internal-Api-Key";

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var expectedKey = context.HttpContext.RequestServices
            .GetRequiredService<IOptions<FakeProviderOptions>>()
            .Value.MerchantApiKey;

        if (!IsValid(context.HttpContext.Request, expectedKey))
            context.Result = new UnauthorizedResult();
    }

    private static bool IsValid(HttpRequest request, string? expectedKey)
    {
        if (string.IsNullOrEmpty(expectedKey) ||
            !request.Headers.TryGetValue(HeaderName, out var values) ||
            values.Count != 1 ||
            string.IsNullOrEmpty(values[0]))
        {
            return false;
        }

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey));
        var receivedHash = SHA256.HashData(Encoding.UTF8.GetBytes(values[0]!));

        return CryptographicOperations.FixedTimeEquals(expectedHash, receivedHash);
    }
}
