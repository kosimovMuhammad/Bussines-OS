using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CampaignsAndWebForms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "campaigns",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    channel = table.Column<int>(type: "integer", nullable: false),
                    subject = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    text = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    audience = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<int>(type: "integer", nullable: false),
                    createdById = table.Column<string>(type: "text", nullable: false),
                    total = table.Column<int>(type: "integer", nullable: false),
                    sent = table.Column<int>(type: "integer", nullable: false),
                    failed = table.Column<int>(type: "integer", nullable: false),
                    skipped = table.Column<int>(type: "integer", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_campaigns", x => x.id);
                    table.ForeignKey(
                        name: "FK_campaigns_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_campaigns_users_createdById",
                        column: x => x.createdById,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "web_forms",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    publicKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    buttonText = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    successMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    askEmail = table.Column<bool>(type: "boolean", nullable: false),
                    askPhone = table.Column<bool>(type: "boolean", nullable: false),
                    askCompany = table.Column<bool>(type: "boolean", nullable: false),
                    askMessage = table.Column<bool>(type: "boolean", nullable: false),
                    createDeal = table.Column<bool>(type: "boolean", nullable: false),
                    pipelineId = table.Column<string>(type: "text", nullable: true),
                    stageId = table.Column<string>(type: "text", nullable: true),
                    ownerId = table.Column<string>(type: "text", nullable: true),
                    tag = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    color = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    isActive = table.Column<bool>(type: "boolean", nullable: false),
                    submissions = table.Column<int>(type: "integer", nullable: false),
                    lastSubmissionAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_web_forms", x => x.id);
                    table.ForeignKey(
                        name: "FK_web_forms_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "campaign_recipients",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    campaignId = table.Column<string>(type: "text", nullable: false),
                    contactId = table.Column<string>(type: "text", nullable: false),
                    contactName = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    status = table.Column<int>(type: "integer", nullable: false),
                    error = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    communicationId = table.Column<string>(type: "text", nullable: true),
                    sentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_campaign_recipients", x => x.id);
                    table.ForeignKey(
                        name: "FK_campaign_recipients_campaigns_campaignId",
                        column: x => x.campaignId,
                        principalTable: "campaigns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_campaign_recipients_campaignId_status",
                table: "campaign_recipients",
                columns: new[] { "campaignId", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_campaigns_companyId_createdAt",
                table: "campaigns",
                columns: new[] { "companyId", "createdAt" });

            migrationBuilder.CreateIndex(
                name: "IX_campaigns_createdById",
                table: "campaigns",
                column: "createdById");

            migrationBuilder.CreateIndex(
                name: "IX_web_forms_companyId",
                table: "web_forms",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_web_forms_publicKey",
                table: "web_forms",
                column: "publicKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "campaign_recipients");

            migrationBuilder.DropTable(
                name: "web_forms");

            migrationBuilder.DropTable(
                name: "campaigns");
        }
    }
}
