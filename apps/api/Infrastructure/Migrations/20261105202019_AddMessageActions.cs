using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMessageActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "blockedAt",
                table: "conversations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "blockedByUserId",
                table: "conversations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "isBlocked",
                table: "conversations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "buttonsJson",
                table: "communications",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "message_reports",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    communicationId = table.Column<string>(type: "text", nullable: false),
                    conversationId = table.Column<string>(type: "text", nullable: false),
                    reporterUserId = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    senderBlocked = table.Column<bool>(type: "boolean", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    resolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    resolvedByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_reports", x => x.id);
                    table.ForeignKey(
                        name: "FK_message_reports_communications_communicationId",
                        column: x => x.communicationId,
                        principalTable: "communications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_message_reports_users_reporterUserId",
                        column: x => x.reporterUserId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_message_reports_communicationId",
                table: "message_reports",
                column: "communicationId");

            migrationBuilder.CreateIndex(
                name: "IX_message_reports_companyId_createdAt",
                table: "message_reports",
                columns: new[] { "companyId", "createdAt" });

            migrationBuilder.CreateIndex(
                name: "IX_message_reports_reporterUserId",
                table: "message_reports",
                column: "reporterUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "message_reports");

            migrationBuilder.DropColumn(
                name: "blockedAt",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "blockedByUserId",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "isBlocked",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "buttonsJson",
                table: "communications");
        }
    }
}
