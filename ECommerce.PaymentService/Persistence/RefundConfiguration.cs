using ECommerce.PaymentService.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ECommerce.PaymentService.Persistence;

public class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    private const int Pending = (int)RefundStatus.Pending;
    private const int Succeeded = (int)RefundStatus.Succeeded;
    private const int Failed = (int)RefundStatus.Failed;

    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("Refunds", table =>
        {
            table.HasCheckConstraint(
                "CK_Refunds_Amount_Positive",
                "[Amount] > 0");

            table.HasCheckConstraint(
                "CK_Refunds_Status",
                $"[Status] IN ({Pending}, {Succeeded}, {Failed})");

            table.HasCheckConstraint(
                "CK_Refunds_CompletedAtUtc",
                $"([Status] = {Pending} AND [CompletedAtUtc] IS NULL) OR " +
                $"([Status] <> {Pending} AND [CompletedAtUtc] IS NOT NULL)");

            table.HasCheckConstraint(
                "CK_Refunds_Pending_HasNoResult",
                $"[Status] <> {Pending} OR " +
                "([ProviderRefundId] IS NULL AND [FailureCode] IS NULL)");

            table.HasCheckConstraint(
                "CK_Refunds_Succeeded_HasProviderRefundId",
                $"[Status] <> {Succeeded} OR " +
                "([ProviderRefundId] IS NOT NULL AND [FailureCode] IS NULL)");

            table.HasCheckConstraint(
                "CK_Refunds_Failed_HasFailureCode",
                $"[Status] <> {Failed} OR [FailureCode] IS NOT NULL");
        });

        builder.HasKey(refund => refund.Id);

        builder.Property(refund => refund.Id)
            .ValueGeneratedNever();

        builder.Property(refund => refund.Amount)
            .HasPrecision(18, 2);

        builder.Property(refund => refund.Currency)
            .HasMaxLength(3)
            .IsRequired();

        builder.Property(refund => refund.ProviderRefundId)
            .HasMaxLength(200);

        builder.Property(refund => refund.FailureCode)
            .HasMaxLength(100);

        builder.HasOne<Payment>()
            .WithMany()
            .HasForeignKey(refund => refund.PaymentId)
            .OnDelete(DeleteBehavior.NoAction);

        // Serves the reserved-amount SUM of one payment without touching
        // the base table.
        builder.HasIndex(refund => new { refund.PaymentId, refund.Status })
            .IncludeProperties(refund => refund.Amount);

        builder.HasIndex(refund => refund.ProviderRefundId)
            .IsUnique()
            .HasFilter("[ProviderRefundId] IS NOT NULL");
    }
}
