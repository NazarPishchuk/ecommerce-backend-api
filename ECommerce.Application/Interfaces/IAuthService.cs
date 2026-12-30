using ECommerce.Application.Authentication;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IAuthService
{
    Task<Result<RegisterResponse>> RegisterAsync(
        RegisterRequest request, 
        CancellationToken cancellationToken);

    /// <summary>
    /// Starts a session. The session of <paramref name="currentRefreshToken"/>,
    /// the one this browser used before, ends if the login succeeds.
    /// </summary>
    Task<Result<AuthSession>> LoginAsync(
        LoginRequest request,
        string? currentRefreshToken,
        CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="LoginAsync"/>, but for a demo account and without a
    /// password. Ignores a lockout: anybody could lock a shared account.
    /// </summary>
    Task<Result<AuthSession>> DemoLoginAsync(
        DemoLoginRequest request,
        string? currentRefreshToken,
        CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the refresh token. Fails only if the token itself cannot be
    /// used; an infrastructure error is thrown instead.
    /// </summary>
    Task<Result<AuthSession>> RefreshAsync(
        string? refreshToken,
        CancellationToken cancellationToken);

    /// <summary>
    /// Ends only the session of this token. The user's other sessions and
    /// token version do not change.
    /// </summary>
    Task LogoutAsync(
        string? refreshToken);

    Task<Result<CurrentUserDto>> GetCurrentUserAsync(
        string userId);
    Task<Result> ConfirmEmailAsync(
        string userId, 
        string token);
    Task<Result> ResendEmailAsync(
        string email, 
        CancellationToken cancellationToken);
    Task<Result<LoginResponse>> GenerateAccessTokenAsync(
        string userId);
}
