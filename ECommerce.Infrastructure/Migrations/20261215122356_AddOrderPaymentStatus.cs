using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ECommerce.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderPaymentStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PaymentAttemptId",
                table: "Orders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PaymentStatus",
                table: "Orders",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReservationExpiresAtUtc",
                table: "Orders",
                type: "datetimeoffset",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_PaidState",
                table: "Orders",
                sql: "([PaymentStatus] IN ('Paid', 'PartiallyRefunded', 'Refunded') AND [PaymentId] IS NOT NULL AND [PaidAtUtc] IS NOT NULL) OR ([PaymentStatus] IN ('Unpaid', 'PaymentPending') AND [PaymentId] IS NULL AND [PaidAtUtc] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_PaymentStatus",
                table: "Orders",
                sql: "[PaymentStatus] IN ('Unpaid', 'PaymentPending', 'Paid', 'PartiallyRefunded', 'Refunded')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Orders_PendingAttempt",
                table: "Orders",
                sql: "[PaymentStatus] <> 'PaymentPending' OR [PaymentAttemptId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_PaidState",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_PaymentStatus",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Orders_PendingAttempt",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PaymentAttemptId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PaymentStatus",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ReservationExpiresAtUtc",
                table: "Orders");
        }
    }
}
