using ECommerce.Application.DTOs.Authentication;

namespace ECommerce.Application.Authentication;

/// <summary>
/// The result of a login or refresh. Only <paramref name="Response"/> may be
/// sent in a response body; the refresh token belongs in its cookie.
/// </summary>
public sealed record AuthSession(
    LoginResponse Response,
    string RefreshToken,
    DateTimeOffset ExpiresAtUtc);
