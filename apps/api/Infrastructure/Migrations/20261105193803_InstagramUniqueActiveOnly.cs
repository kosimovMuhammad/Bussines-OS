using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class InstagramUniqueActiveOnly : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_instagram_accounts_instagramBusinessAccountId",
                table: "instagram_accounts");

            migrationBuilder.CreateIndex(
                name: "IX_instagram_accounts_instagramBusinessAccountId",
                table: "instagram_accounts",
                column: "instagramBusinessAccountId",
                unique: true,
                filter: "\"isActive\" = true");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_instagram_accounts_instagramBusinessAccountId",
                table: "instagram_accounts");

            migrationBuilder.CreateIndex(
                name: "IX_instagram_accounts_instagramBusinessAccountId",
                table: "instagram_accounts",
                column: "instagramBusinessAccountId",
                unique: true);
        }
    }
}
