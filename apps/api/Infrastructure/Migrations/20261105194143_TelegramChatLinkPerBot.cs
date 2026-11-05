using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TelegramChatLinkPerBot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_telegram_chat_links_companyId_chatId",
                table: "telegram_chat_links");

            migrationBuilder.AddColumn<string>(
                name: "telegramAccountId",
                table: "telegram_chat_links",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_telegram_chat_links_companyId_telegramAccountId_chatId",
                table: "telegram_chat_links",
                columns: new[] { "companyId", "telegramAccountId", "chatId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_telegram_chat_links_companyId_telegramAccountId_chatId",
                table: "telegram_chat_links");

            migrationBuilder.DropColumn(
                name: "telegramAccountId",
                table: "telegram_chat_links");

            migrationBuilder.CreateIndex(
                name: "IX_telegram_chat_links_companyId_chatId",
                table: "telegram_chat_links",
                columns: new[] { "companyId", "chatId" },
                unique: true);
        }
    }
}
