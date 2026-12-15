namespace ECommerce.FakePaymentProvider.DTOs;

/// <summary>
/// Machine-readable reasons for refusing to create a payment session
/// (HTTP 409 with a <c>code</c> field).
/// </summary>
public static class ProviderErrorCodes
{
    /// <summary>No session exists and its deadline has passed; none was created.</summary>
    public const string SessionExpired = "Session.Expired";

    /// <summary>A session with this payment id exists with other parameters.</summary>
    public const string ParametersMismatch = "Session.ParametersMismatch";
}

public record ProviderError(string Code, string Error);
