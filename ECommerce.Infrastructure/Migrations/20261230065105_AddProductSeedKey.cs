using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ECommerce.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddProductSeedKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SeedKey",
                table: "Products",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            // Until now only the demo seeder could set an image, so every row
            // with one is a demo product. EXEC compiles the statement after the
            // column exists, also in a generated script.
            migrationBuilder.Sql(
                "EXEC(N'UPDATE [Products] SET [SeedKey] = [ImageUrl] WHERE [ImageUrl] IS NOT NULL');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SeedKey",
                table: "Products");
        }
    }
}
