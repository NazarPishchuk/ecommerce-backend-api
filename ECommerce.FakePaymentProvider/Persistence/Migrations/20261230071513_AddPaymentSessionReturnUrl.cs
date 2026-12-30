using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ECommerce.FakePaymentProvider.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentSessionReturnUrl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReturnUrl",
                table: "PaymentSessions",
                type: "nvarchar(2048)",
                maxLength: 2048,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReturnUrl",
                table: "PaymentSessions");
        }
    }
}
