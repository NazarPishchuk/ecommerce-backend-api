using ECommerce.Application.Authentication;
using ECommerce.Application.Interfaces;
using ECommerce.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public sealed class RefreshTokenRepository(
    ECommerceDbContext dbContext) : IRefreshTokenRepository
{
    public void Add(RefreshToken token)
    {
        dbContext.RefreshTokens.Add(token);
    }

    public Task<RefreshTokenState?> GetStateAsync(
        byte[] tokenHash,
        CancellationToken cancellationToken)
    {
        return dbContext.RefreshTokens
            .Where(token => token.TokenHash == tokenHash)
            .Select(token => new RefreshTokenState(
                token.Id,
                token.SessionId,
                token.UserId,
                token.SessionExpiresAtUtc,
                token.ReplacedAtUtc,
                dbContext.RefreshTokens.Any(other =>
                    other.SessionId == token.SessionId &&
                    other.RevokedAtUtc != null)))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> TryReplaceAsync(
        long tokenId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.RefreshTokens
            .Where(token =>
                token.Id == tokenId &&
                token.ReplacedAtUtc == null &&
                token.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    token => token.ReplacedAtUtc,
                    now),
                cancellationToken);

        return affectedRows == 1;
    }

    public Task RevokeSessionAsync(
        Guid sessionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return dbContext.RefreshTokens
            .Where(token =>
                token.SessionId == sessionId &&
                token.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    token => token.RevokedAtUtc,
                    now),
                cancellationToken);
    }

    public Task DeleteExpiredSessionsAsync(
        string userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return dbContext.RefreshTokens
            .Where(token =>
                token.UserId == userId &&
                token.SessionExpiresAtUtc <= now)
            .ExecuteDeleteAsync(cancellationToken);
    }
}
