using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCallLogs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "call_logs",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    callerUserId = table.Column<string>(type: "text", nullable: false),
                    calleeUserId = table.Column<string>(type: "text", nullable: false),
                    isVideo = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<int>(type: "integer", nullable: false),
                    startedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    answeredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    endedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    durationSec = table.Column<int>(type: "integer", nullable: true),
                    endReason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_call_logs", x => x.id);
                    table.ForeignKey(
                        name: "FK_call_logs_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_call_logs_users_calleeUserId",
                        column: x => x.calleeUserId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_call_logs_users_callerUserId",
                        column: x => x.callerUserId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_call_logs_calleeUserId",
                table: "call_logs",
                column: "calleeUserId");

            migrationBuilder.CreateIndex(
                name: "IX_call_logs_callerUserId",
                table: "call_logs",
                column: "callerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_call_logs_companyId_calleeUserId_startedAt",
                table: "call_logs",
                columns: new[] { "companyId", "calleeUserId", "startedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_call_logs_companyId_callerUserId_startedAt",
                table: "call_logs",
                columns: new[] { "companyId", "callerUserId", "startedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "call_logs");
        }
    }
}
