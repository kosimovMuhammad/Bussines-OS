using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddInboundEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "emailSyncCursor",
                table: "oauth_connections",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "emailSyncError",
                table: "oauth_connections",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "emailSyncedAt",
                table: "oauth_connections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "htmlBody",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "internetMessageId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "subject",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_communications_companyId_internetMessageId",
                table: "communications",
                columns: new[] { "companyId", "internetMessageId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_communications_companyId_internetMessageId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "emailSyncCursor",
                table: "oauth_connections");

            migrationBuilder.DropColumn(
                name: "emailSyncError",
                table: "oauth_connections");

            migrationBuilder.DropColumn(
                name: "emailSyncedAt",
                table: "oauth_connections");

            migrationBuilder.DropColumn(
                name: "htmlBody",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "internetMessageId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "subject",
                table: "communications");
        }
    }
}
