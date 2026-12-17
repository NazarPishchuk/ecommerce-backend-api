using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ECommerce.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSellerOrderRefunds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "RefundId",
                table: "SellerOrders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundStatus",
                table: "SellerOrders",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "None");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RefundedAtUtc",
                table: "SellerOrders",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SellerOrders_RefundId",
                table: "SellerOrders",
                column: "RefundId",
                unique: true,
                filter: "[RefundId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SellerOrders_RefundRequiresRejected",
                table: "SellerOrders",
                sql: "[RefundStatus] = 'None' OR [Status] = 'Rejected'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SellerOrders_RefundState",
                table: "SellerOrders",
                sql: "([RefundStatus] = 'None' AND [RefundId] IS NULL AND [RefundedAtUtc] IS NULL) OR ([RefundStatus] IN ('Pending', 'Failed') AND [RefundId] IS NOT NULL AND [RefundedAtUtc] IS NULL) OR ([RefundStatus] = 'Succeeded' AND [RefundId] IS NOT NULL AND [RefundedAtUtc] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SellerOrders_RefundStatus",
                table: "SellerOrders",
                sql: "[RefundStatus] IN ('None', 'Pending', 'Succeeded', 'Failed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SellerOrders_RefundId",
                table: "SellerOrders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SellerOrders_RefundRequiresRejected",
                table: "SellerOrders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SellerOrders_RefundState",
                table: "SellerOrders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SellerOrders_RefundStatus",
                table: "SellerOrders");

            migrationBuilder.DropColumn(
                name: "RefundId",
                table: "SellerOrders");

            migrationBuilder.DropColumn(
                name: "RefundStatus",
                table: "SellerOrders");

            migrationBuilder.DropColumn(
                name: "RefundedAtUtc",
                table: "SellerOrders");
        }
    }
}
