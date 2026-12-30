namespace ECommerce.Domain.Entities;

/// <summary>
/// One refresh token of a session. A login starts a session; every refresh
/// replaces its token by a new one with the same <see cref="SessionId"/>.
/// </summary>
public class RefreshToken
{
    public long Id { get; set; }

    /// <summary>Shared by all tokens of one login.</summary>
    public Guid SessionId { get; set; }

    public string UserId { get; set; } = null!;

    /// <summary>SHA-256 of the token. The token itself is never stored.</summary>
    public byte[] TokenHash { get; set; } = null!;

    /// <summary>End of the session, set at login. Refreshing does not move it.</summary>
    public DateTimeOffset SessionExpiresAtUtc { get; set; }

    public DateTimeOffset? ReplacedAtUtc { get; set; }

    /// <summary>
    /// A session is revoked as soon as any of its tokens is: a token issued
    /// while the session is being revoked may miss this mark itself.
    /// </summary>
    public DateTimeOffset? RevokedAtUtc { get; set; }
}
