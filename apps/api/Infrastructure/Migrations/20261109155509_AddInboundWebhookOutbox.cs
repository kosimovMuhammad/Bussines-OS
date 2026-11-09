using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddInboundWebhookOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "inbound_webhook_events",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    dedupeKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    payload = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<int>(type: "integer", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    nextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    lockedUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    lastError = table.Column<string>(type: "text", nullable: true),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    processedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inbound_webhook_events", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_inbound_webhook_events_provider_dedupeKey",
                table: "inbound_webhook_events",
                columns: new[] { "provider", "dedupeKey" },
                unique: true,
                filter: "\"dedupeKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_inbound_webhook_events_status_nextAttemptAt",
                table: "inbound_webhook_events",
                columns: new[] { "status", "nextAttemptAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inbound_webhook_events");
        }
    }
}
