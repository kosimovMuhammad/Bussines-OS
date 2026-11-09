using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddConfigurablePipelines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "lostReason",
                table: "deals",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pipelineId",
                table: "deals",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "stageId",
                table: "deals",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "deal_stage_history",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    dealId = table.Column<string>(type: "text", nullable: false),
                    fromStageId = table.Column<string>(type: "text", nullable: true),
                    fromStageName = table.Column<string>(type: "text", nullable: true),
                    toStageId = table.Column<string>(type: "text", nullable: false),
                    toStageName = table.Column<string>(type: "text", nullable: false),
                    changedById = table.Column<string>(type: "text", nullable: true),
                    lostReason = table.Column<string>(type: "text", nullable: true),
                    changedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deal_stage_history", x => x.id);
                    table.ForeignKey(
                        name: "FK_deal_stage_history_deals_dealId",
                        column: x => x.dealId,
                        principalTable: "deals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_deal_stage_history_users_changedById",
                        column: x => x.changedById,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "pipelines",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    isDefault = table.Column<bool>(type: "boolean", nullable: false),
                    order = table.Column<int>(type: "integer", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pipelines", x => x.id);
                    table.ForeignKey(
                        name: "FK_pipelines_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pipeline_stages",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    pipelineId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    order = table.Column<int>(type: "integer", nullable: false),
                    defaultProbability = table.Column<int>(type: "integer", nullable: false),
                    color = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    type = table.Column<int>(type: "integer", nullable: false),
                    legacyStage = table.Column<int>(type: "integer", nullable: true),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pipeline_stages", x => x.id);
                    table.ForeignKey(
                        name: "FK_pipeline_stages_pipelines_pipelineId",
                        column: x => x.pipelineId,
                        principalTable: "pipelines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_deals_pipelineId",
                table: "deals",
                column: "pipelineId");

            migrationBuilder.CreateIndex(
                name: "IX_deals_stageId",
                table: "deals",
                column: "stageId");

            migrationBuilder.CreateIndex(
                name: "IX_deal_stage_history_changedById",
                table: "deal_stage_history",
                column: "changedById");

            migrationBuilder.CreateIndex(
                name: "IX_deal_stage_history_companyId",
                table: "deal_stage_history",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_deal_stage_history_dealId_changedAt",
                table: "deal_stage_history",
                columns: new[] { "dealId", "changedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_pipeline_stages_companyId",
                table: "pipeline_stages",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_pipeline_stages_pipelineId_order",
                table: "pipeline_stages",
                columns: new[] { "pipelineId", "order" });

            migrationBuilder.CreateIndex(
                name: "IX_pipelines_companyId",
                table: "pipelines",
                column: "companyId");

            migrationBuilder.AddForeignKey(
                name: "FK_deals_pipeline_stages_stageId",
                table: "deals",
                column: "stageId",
                principalTable: "pipeline_stages",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_deals_pipelines_pipelineId",
                table: "deals",
                column: "pipelineId",
                principalTable: "pipelines",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            foreach (var statement in PipelineBackfillSql.Statements(ConversationBackfillSql.DialectFor(migrationBuilder.ActiveProvider)))
            {
                migrationBuilder.Sql(statement);
            }

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_deals_pipeline_stages_stageId",
                table: "deals");

            migrationBuilder.DropForeignKey(
                name: "FK_deals_pipelines_pipelineId",
                table: "deals");

            migrationBuilder.DropTable(
                name: "deal_stage_history");

            migrationBuilder.DropTable(
                name: "pipeline_stages");

            migrationBuilder.DropTable(
                name: "pipelines");

            migrationBuilder.DropIndex(
                name: "IX_deals_pipelineId",
                table: "deals");

            migrationBuilder.DropIndex(
                name: "IX_deals_stageId",
                table: "deals");

            migrationBuilder.DropColumn(
                name: "lostReason",
                table: "deals");

            migrationBuilder.DropColumn(
                name: "pipelineId",
                table: "deals");

            migrationBuilder.DropColumn(
                name: "stageId",
                table: "deals");
        }
    }
}
