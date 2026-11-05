using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPendingAttachments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "linkTitle",
                table: "message_attachments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "linkUrl",
                table: "message_attachments",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "pending_attachments",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    uploadedByUserId = table.Column<string>(type: "text", nullable: false),
                    conversationId = table.Column<string>(type: "text", nullable: true),
                    type = table.Column<int>(type: "integer", nullable: false),
                    storageKey = table.Column<string>(type: "text", nullable: false),
                    mimeType = table.Column<string>(type: "text", nullable: false),
                    fileName = table.Column<string>(type: "text", nullable: true),
                    sizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    durationSec = table.Column<int>(type: "integer", nullable: true),
                    waveform = table.Column<string>(type: "text", nullable: true),
                    width = table.Column<int>(type: "integer", nullable: true),
                    height = table.Column<int>(type: "integer", nullable: true),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pending_attachments", x => x.id);
                    table.ForeignKey(
                        name: "FK_pending_attachments_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pending_attachments_users_uploadedByUserId",
                        column: x => x.uploadedByUserId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_pending_attachments_companyId_uploadedByUserId",
                table: "pending_attachments",
                columns: new[] { "companyId", "uploadedByUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_pending_attachments_expiresAt",
                table: "pending_attachments",
                column: "expiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_pending_attachments_uploadedByUserId",
                table: "pending_attachments",
                column: "uploadedByUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pending_attachments");

            migrationBuilder.DropColumn(
                name: "linkTitle",
                table: "message_attachments");

            migrationBuilder.DropColumn(
                name: "linkUrl",
                table: "message_attachments");
        }
    }
}
