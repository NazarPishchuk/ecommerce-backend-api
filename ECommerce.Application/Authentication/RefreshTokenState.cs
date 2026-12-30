namespace ECommerce.Application.Authentication;

public sealed record RefreshTokenState(
    long Id,
    Guid SessionId,
    string UserId,
    DateTimeOffset SessionExpiresAtUtc,
    DateTimeOffset? ReplacedAtUtc,
    bool IsSessionRevoked);
