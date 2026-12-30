using System.Security.Cryptography;
using ECommerce.Domain.Entities;
using ECommerce.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ECommerce.Infrastructure.Persistence.Configurations;

public sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.Property(token => token.TokenHash)
            .HasColumnType($"binary({SHA256.HashSizeInBytes})");

        builder.HasIndex(token => token.TokenHash)
            .IsUnique();

        // Revocation and its check work on a whole session.
        builder.HasIndex(token => token.SessionId);

        // Finds the user's expired sessions at login.
        builder.HasIndex(token => new { token.UserId, token.SessionExpiresAtUtc });

        builder
            .HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(token => token.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
