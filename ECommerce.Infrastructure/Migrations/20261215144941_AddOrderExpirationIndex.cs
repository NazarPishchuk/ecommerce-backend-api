using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ECommerce.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderExpirationIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Orders_ReservationExpiresAtUtc",
                table: "Orders",
                column: "ReservationExpiresAtUtc",
                filter: "[Status] = N'Pending'")
                .Annotation("SqlServer:Include", new[] { "PaymentStatus" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_ReservationExpiresAtUtc",
                table: "Orders");
        }
    }
}
