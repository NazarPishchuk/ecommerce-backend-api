using ECommerce.Application.Authentication;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Constants;

namespace ECommerce.Application.Services;

public sealed class AuthService(
                IIdentityService identityService,
                IJwtTokenGenerator jwtTokenGenerator,
                IUnitOfWork unitOfWork,
                IOutboxWriter outboxWriter,
                ICartRepository cartRepository,
                IRefreshTokenRepository refreshTokenRepository,
                AuthSessionOptions sessionOptions,
                IDemoMode demoMode,
                TimeProvider timeProvider) : IAuthService
{
    /// <summary>
    /// Browser tabs share the cookie and may refresh at the same time. Within
    /// this time a replaced token is taken for such a tab, later for a stolen one.
    /// </summary>
    private static readonly TimeSpan ReuseGracePeriod = TimeSpan.FromSeconds(30);

    public async Task<Result<RegisterResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        var emailExists = await identityService.EmailExistsAsync(request.Email);

        if (emailExists)
        {
            return Result<RegisterResponse>.Failure(
                new Error(
                    AuthErrorCodes.EmailAlreadyExists,
                    ErrorType.Conflict,
                    "User with this email already exists."));
        }

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var createResult = await identityService.CreateUserAsync(
            request.FirstName,
            request.LastName,
            request.Email,
            request.Password,
            AppRoles.Customer);

        if (createResult.IsFailure)
        {
            await transaction.RollbackAsync();

            return Result<RegisterResponse>.Failure(createResult.Error!);
        }

        var userId = createResult.Value!;

        var cart = new Cart
        {
            UserId = userId
        };

        cartRepository.Add(cart);

        var tokenResult = await identityService.GenerateEmailConfirmationTokenAsync(userId);

        if (tokenResult.IsFailure)
        {
            await transaction.RollbackAsync();

            return Result<RegisterResponse>.Failure(tokenResult.Error!);
        }

        var message = new EmailConfirmationRequested(userId, request.Email, tokenResult.Value!);

        outboxWriter.Add(message, MessageRoutingKeys.EmailConfirmationRequested);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return Result<RegisterResponse>.Success(
            new RegisterResponse(userId));
    }

    public async Task<Result<AuthSession>> LoginAsync(
        LoginRequest request,
        string? currentRefreshToken,
        CancellationToken cancellationToken)
    {
        var userIdResult =
            await identityService.ValidateCredentialsAsync(
                request.Email,
                request.Password);

        if (userIdResult.IsFailure)
        {
            return Result<AuthSession>.Failure(
                userIdResult.Error!);
        }

        return await StartSessionAsync(
            userIdResult.Value!,
            currentRefreshToken,
            cancellationToken);
    }

    public async Task<Result<AuthSession>> DemoLoginAsync(
        DemoLoginRequest request,
        string? currentRefreshToken,
        CancellationToken cancellationToken)
    {
        var userId = demoMode.FindUserId(request.Account);

        if (userId is null)
        {
            return Result<AuthSession>.Failure(
                new Error(
                    AuthErrorCodes.UnknownDemoAccount,
                    ErrorType.Validation,
                    "Unknown demo account."));
        }

        return await StartSessionAsync(userId, currentRefreshToken, cancellationToken);
    }

    /// <summary>Signs in a user whose identity has already been checked.</summary>
    private async Task<Result<AuthSession>> StartSessionAsync(
        string userId,
        string? currentRefreshToken,
        CancellationToken cancellationToken)
    {
        var accessResult = await GenerateAccessTokenAsync(userId);

        if (accessResult.IsFailure)
        {
            return Result<AuthSession>.Failure(accessResult.Error!);
        }

        var now = timeProvider.GetUtcNow();

        await refreshTokenRepository.DeleteExpiredSessionsAsync(
            userId,
            now,
            cancellationToken);

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        await RevokeSessionOfAsync(currentRefreshToken, now, cancellationToken);

        var session = await IssueRefreshTokenAsync(
            accessResult.Value!,
            Guid.NewGuid(),
            userId,
            now + sessionOptions.Lifetime,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return Result<AuthSession>.Success(session);
    }

    public async Task<Result<AuthSession>> RefreshAsync(
        string? refreshToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            return InvalidRefreshToken();
        }

        var tokenHash = RefreshTokenSecret.Hash(refreshToken);
        var now = timeProvider.GetUtcNow();

        var token = await refreshTokenRepository.GetStateAsync(tokenHash, cancellationToken);

        if (token is null ||
            token.IsSessionRevoked ||
            token.SessionExpiresAtUtc <= now ||
            !demoMode.AllowsSessionOf(token.UserId))
        {
            return InvalidRefreshToken();
        }

        var accessResult = await GenerateAccessTokenAsync(token.UserId);

        // Only possible if the user was deleted after the token was read.
        if (accessResult.IsFailure)
        {
            return InvalidRefreshToken();
        }

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        if (!await refreshTokenRepository.TryReplaceAsync(token.Id, now, cancellationToken))
        {
            // Read again: another request may have changed the token just now.
            token = await refreshTokenRepository.GetStateAsync(tokenHash, cancellationToken);

            if (token is null || token.IsSessionRevoked)
            {
                return InvalidRefreshToken();
            }

            if (now - token.ReplacedAtUtc > ReuseGracePeriod)
            {
                // Must be saved although the request fails, even if the
                // client has already disconnected.
                await refreshTokenRepository.RevokeSessionAsync(
                    token.SessionId,
                    now,
                    CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);

                return InvalidRefreshToken();
            }
        }

        var session = await IssueRefreshTokenAsync(
            accessResult.Value!,
            token.SessionId,
            token.UserId,
            token.SessionExpiresAtUtc,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return Result<AuthSession>.Success(session);
    }

    public Task LogoutAsync(string? refreshToken)
    {
        // Not cancelled when the browser leaves the page during sign-out.
        return RevokeSessionOfAsync(
            refreshToken,
            timeProvider.GetUtcNow(),
            CancellationToken.None);
    }

    public Task<Result<CurrentUserDto>> GetCurrentUserAsync(string userId)
    {
        return identityService.GetCurrentUserAsync(userId);
    }

    public async Task<Result> ConfirmEmailAsync(string userId, string token)
    {
        return await identityService.ConfirmEmailAsync(userId, token);
    }

    public async Task<Result> ResendEmailAsync(string email, CancellationToken cancellationToken)
    {
        var userIdResult = await identityService.GetUnconfirmedUserIdByEmailAsync(email);

        if (userIdResult.IsFailure)
        {
            if (userIdResult.Error!.Code is AuthErrorCodes.UserNotFound or AuthErrorCodes.EmailAlreadyConfirmed)
                return Result.Success();

            return Result.Failure(userIdResult.Error!);
        }

        var tokenResult = await identityService.GenerateEmailConfirmationTokenAsync(userIdResult.Value!);

        if (tokenResult.IsFailure)
        {
            return Result.Failure(tokenResult.Error!);
        }

        var message = new EmailConfirmationRequested(userIdResult.Value!, email, tokenResult.Value!);

        outboxWriter.Add(message, MessageRoutingKeys.EmailConfirmationRequested);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result<LoginResponse>> GenerateAccessTokenAsync(string userId)
    {
        var emailResult = await identityService.GetEmailAsync(userId);

        if (emailResult.IsFailure)
        {
            return Result<LoginResponse>.Failure(emailResult.Error!);
        }

        var rolesResult = await identityService.GetRolesAsync(userId);

        if (rolesResult.IsFailure)
        {
            return Result<LoginResponse>.Failure(rolesResult.Error!);
        }

        var tokenVersionResult = await identityService.GetTokenVersionAsync(userId);

        if (tokenVersionResult.IsFailure)
        {
            return Result<LoginResponse>.Failure(
                tokenVersionResult.Error!);
        }

        var response = jwtTokenGenerator.GenerateToken(
            userId,
            emailResult.Value!,
            rolesResult.Value!,
            tokenVersionResult.Value);

        return Result<LoginResponse>.Success(response);
    }

    private async Task RevokeSessionOfAsync(
        string? refreshToken,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            return;
        }

        var token = await refreshTokenRepository.GetStateAsync(
            RefreshTokenSecret.Hash(refreshToken),
            cancellationToken);

        if (token is not null)
        {
            await refreshTokenRepository.RevokeSessionAsync(
                token.SessionId,
                now,
                cancellationToken);
        }
    }

    private async Task<AuthSession> IssueRefreshTokenAsync(
        LoginResponse response,
        Guid sessionId,
        string userId,
        DateTimeOffset sessionExpiresAtUtc,
        CancellationToken cancellationToken)
    {
        var refreshToken = RefreshTokenSecret.Create();

        refreshTokenRepository.Add(new RefreshToken
        {
            SessionId = sessionId,
            UserId = userId,
            TokenHash = RefreshTokenSecret.Hash(refreshToken),
            SessionExpiresAtUtc = sessionExpiresAtUtc
        });

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return new AuthSession(response, refreshToken, sessionExpiresAtUtc);
    }

    private static Result<AuthSession> InvalidRefreshToken()
    {
        return Result<AuthSession>.Failure(
            new Error(
                AuthErrorCodes.InvalidRefreshToken,
                ErrorType.Unauthorized,
                "The session is invalid or has expired. Please sign in again."));
    }
}
