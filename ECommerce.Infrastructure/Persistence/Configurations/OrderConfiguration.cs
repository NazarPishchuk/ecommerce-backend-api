using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ECommerce.Infrastructure.Persistence.Configurations;

public class OrderConfiguration
    : IEntityTypeConfiguration<Order>
{
    public void Configure(
        EntityTypeBuilder<Order> builder)
    {
        builder.Property(x => x.TotalAmount)
            .HasPrecision(18, 2);

        builder
            .HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.Status)
          .HasConversion<string>()
          .HasMaxLength(50);

        builder.Property(x => x.PaymentStatus)
            .HasConversion<string>()
            .HasMaxLength(50);

        // Finds expired reservations: only active orders are indexed, in
        // deadline order (the clustered key Id follows implicitly).
        builder.HasIndex(x => x.ReservationExpiresAtUtc)
            .HasDatabaseName("IX_Orders_ReservationExpiresAtUtc")
            .HasFilter($"[Status] = N'{nameof(OrderStatus.Pending)}'")
            .IncludeProperties(x => x.PaymentStatus);

        builder.ToTable(table =>
        {
            var allStatuses = string.Join(
                ", ",
                Enum.GetNames<OrderPaymentStatus>()
                    .Select(name => $"'{name}'"));

            var paidStatuses =
                $"'{nameof(OrderPaymentStatus.Paid)}', " +
                $"'{nameof(OrderPaymentStatus.PartiallyRefunded)}', " +
                $"'{nameof(OrderPaymentStatus.Refunded)}'";

            var unpaidStatuses =
                $"'{nameof(OrderPaymentStatus.Unpaid)}', " +
                $"'{nameof(OrderPaymentStatus.PaymentPending)}'";

            table.HasCheckConstraint(
                "CK_Orders_PaymentStatus",
                $"[PaymentStatus] IN ({allStatuses})");

            // A successful payment is recorded exactly when the order is in
            // one of the paid states.
            table.HasCheckConstraint(
                "CK_Orders_PaidState",
                $"([PaymentStatus] IN ({paidStatuses}) " +
                "AND [PaymentId] IS NOT NULL AND [PaidAtUtc] IS NOT NULL) " +
                $"OR ([PaymentStatus] IN ({unpaidStatuses}) " +
                "AND [PaymentId] IS NULL AND [PaidAtUtc] IS NULL)");

            table.HasCheckConstraint(
                "CK_Orders_PendingAttempt",
                $"[PaymentStatus] <> '{nameof(OrderPaymentStatus.PaymentPending)}' " +
                "OR [PaymentAttemptId] IS NOT NULL");
        });
    }
}
