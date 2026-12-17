using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ECommerce.Infrastructure.Persistence.Configurations;

public class SellerOrderConfiguration
    : IEntityTypeConfiguration<SellerOrder>
{
    public void Configure(
        EntityTypeBuilder<SellerOrder> builder)
    {
        builder.Property(x => x.StoreName)
            .HasMaxLength(100)
            .IsRequired();

        builder.HasOne(x => x.Order)
            .WithMany(x => x.SellerOrders)
            .HasForeignKey(x => x.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.SellerProfile)
            .WithMany()
            .HasForeignKey(x => x.SellerProfileId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Property(x => x.Status)
            .HasConversion<string>()
            .HasMaxLength(50);

        builder.Property(x => x.RefundStatus)
            .HasConversion<string>()
            .HasMaxLength(50)
            .HasDefaultValue(SellerOrderRefundStatus.None)
            .HasSentinel((SellerOrderRefundStatus)(-1));

        builder.HasIndex(x => x.RefundId)
            .IsUnique()
            .HasDatabaseName("IX_SellerOrders_RefundId")
            .HasFilter("[RefundId] IS NOT NULL");

        builder.ToTable(table =>
        {
            var allRefundStatuses = string.Join(
                ", ",
                Enum.GetNames<SellerOrderRefundStatus>()
                    .Select(name => $"'{name}'"));

            const string none = nameof(SellerOrderRefundStatus.None);
            const string pending = nameof(SellerOrderRefundStatus.Pending);
            const string succeeded = nameof(SellerOrderRefundStatus.Succeeded);
            const string failed = nameof(SellerOrderRefundStatus.Failed);

            table.HasCheckConstraint(
                "CK_SellerOrders_RefundStatus",
                $"[RefundStatus] IN ({allRefundStatuses})");

            // The refund id exists from the request on; the completion time
            // only once the refund succeeded.
            table.HasCheckConstraint(
                "CK_SellerOrders_RefundState",
                $"([RefundStatus] = '{none}' AND [RefundId] IS NULL AND [RefundedAtUtc] IS NULL) " +
                $"OR ([RefundStatus] IN ('{pending}', '{failed}') AND [RefundId] IS NOT NULL AND [RefundedAtUtc] IS NULL) " +
                $"OR ([RefundStatus] = '{succeeded}' AND [RefundId] IS NOT NULL AND [RefundedAtUtc] IS NOT NULL)");

            // Only a rejected seller order is refunded.
            table.HasCheckConstraint(
                "CK_SellerOrders_RefundRequiresRejected",
                $"[RefundStatus] = '{none}' OR [Status] = '{nameof(SellerOrderStatus.Rejected)}'");
        });
    }
}