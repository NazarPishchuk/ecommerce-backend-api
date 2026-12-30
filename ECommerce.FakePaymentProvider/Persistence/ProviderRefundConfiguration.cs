using ECommerce.FakePaymentProvider.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ECommerce.FakePaymentProvider.Persistence;

public class ProviderRefundConfiguration : IEntityTypeConfiguration<ProviderRefund>
{
    /// <summary>Guarantees one decision per merchant refund id.</summary>
    public const string PrimaryKeyName = "PK_Refunds";

    private const int Succeeded = (int)ProviderRefundStatus.Succeeded;
    private const int Failed = (int)ProviderRefundStatus.Failed;

    public void Configure(EntityTypeBuilder<ProviderRefund> builder)
    {
        builder.ToTable("Refunds", table =>
        {
            table.HasCheckConstraint(
                "CK_Refunds_Amount_Positive",
                "[Amount] > 0");

            table.HasCheckConstraint(
                "CK_Refunds_Status",
                $"[Status] IN ({Succeeded}, {Failed})");

            table.HasCheckConstraint(
                "CK_Refunds_FailureCode",
                $"([Status] = {Succeeded} AND [FailureCode] IS NULL) OR " +
                $"([Status] = {Failed} AND [FailureCode] IS NOT NULL)");
        });

        builder.HasKey(refund => refund.RefundId)
            .HasName(PrimaryKeyName);

        builder.Property(refund => refund.RefundId)
            .ValueGeneratedNever();

        builder.Property(refund => refund.Id)
            .HasMaxLength(64)
            .IsRequired();

        builder.HasIndex(refund => refund.Id)
            .IsUnique();

        builder.Property(refund => refund.Amount)
            .HasPrecision(18, 2);

        builder.Property(refund => refund.Currency)
            .HasMaxLength(3)
            .IsRequired();

        builder.Property(refund => refund.FailureCode)
            .HasMaxLength(100);

        builder.Property(refund => refund.CreatedAt)
            .HasPrecision(7);

        builder.HasOne<PaymentSession>()
            .WithMany()
            .HasForeignKey(refund => refund.ProviderPaymentId)
            .OnDelete(DeleteBehavior.NoAction);

        // Serves the refunded-amount SUM of one session.
        builder.HasIndex(refund => new { refund.ProviderPaymentId, refund.Status })
            .IncludeProperties(refund => refund.Amount);
    }
}
