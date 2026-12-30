using ECommerce.Application.Authentication;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Interfaces;

public interface IRefreshTokenRepository
{
    void Add(RefreshToken token);

    Task<RefreshTokenState?> GetStateAsync(
        byte[] tokenHash,
        CancellationToken cancellationToken);

    /// <summary>
    /// Marks the token as replaced. False if it was already replaced or
    /// revoked, also by a request running at the same time.
    /// </summary>
    Task<bool> TryReplaceAsync(
        long tokenId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task RevokeSessionAsync(
        Guid sessionId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task DeleteExpiredSessionsAsync(
        string userId,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
