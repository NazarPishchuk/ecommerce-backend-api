using ECommerce.FakePaymentProvider.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ECommerce.FakePaymentProvider.Persistence;

public class PaymentSessionConfiguration : IEntityTypeConfiguration<PaymentSession>
{
    /// <summary>Guarantees one session per merchant payment id.</summary>
    public const string PaymentIdIndexName = "IX_PaymentSessions_PaymentId";

    private const int Pending = (int)FakePaymentStatus.Pending;
    private const int Succeeded = (int)FakePaymentStatus.Succeeded;
    private const int Failed = (int)FakePaymentStatus.Failed;

    public void Configure(EntityTypeBuilder<PaymentSession> builder)
    {
        builder.ToTable("PaymentSessions", table =>
        {
            table.HasCheckConstraint(
                "CK_PaymentSessions_Amount_Positive",
                "[Amount] > 0");

            table.HasCheckConstraint(
                "CK_PaymentSessions_Status",
                $"[Status] IN ({Pending}, {Succeeded}, {Failed})");

            table.HasCheckConstraint(
                "CK_PaymentSessions_PaidAt",
                $"([Status] = {Succeeded} AND [PaidAt] IS NOT NULL) OR " +
                $"([Status] <> {Succeeded} AND [PaidAt] IS NULL)");
        });

        builder.HasKey(session => session.Id);

        builder.Property(session => session.Id)
            .HasMaxLength(64)
            .ValueGeneratedNever();

        builder.HasIndex(session => session.PaymentId)
            .IsUnique()
            .HasDatabaseName(PaymentIdIndexName);

        builder.Property(session => session.Amount)
            .HasPrecision(18, 2);

        builder.Property(session => session.Currency)
            .HasMaxLength(3)
            .IsRequired();

        builder.Property(session => session.ReturnUrl)
            .HasMaxLength(PaymentSession.MaxReturnUrlLength);

        // 100 ns, the precision of DateTimeOffset: deadlines are compared
        // and PaidAt is resent exactly as it was first stored.
        builder.Property(session => session.ExpiresAtUtc)
            .HasPrecision(7);

        builder.Property(session => session.CreatedAt)
            .HasPrecision(7);

        builder.Property(session => session.PaidAt)
            .HasPrecision(7);
    }
}
