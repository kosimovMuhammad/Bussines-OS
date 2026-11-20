using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Attendance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "lateGraceMinutes",
                table: "company_settings",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<int>(
                name: "workDaysMask",
                table: "company_settings",
                type: "integer",
                nullable: false,
                defaultValue: 31);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "workEnd",
                table: "company_settings",
                type: "time without time zone",
                nullable: false,
                defaultValue: new TimeOnly(18, 0, 0));

            migrationBuilder.AddColumn<TimeOnly>(
                name: "workStart",
                table: "company_settings",
                type: "time without time zone",
                nullable: false,
                defaultValue: new TimeOnly(9, 0, 0));

            migrationBuilder.CreateTable(
                name: "work_days",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    userId = table.Column<string>(type: "text", nullable: false),
                    branchId = table.Column<string>(type: "text", nullable: true),
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    startedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    endedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    pausedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    breakMinutes = table.Column<int>(type: "integer", nullable: false),
                    lateMinutes = table.Column<int>(type: "integer", nullable: false),
                    autoClosed = table.Column<bool>(type: "boolean", nullable: false),
                    startLatitude = table.Column<double>(type: "double precision", nullable: true),
                    startLongitude = table.Column<double>(type: "double precision", nullable: true),
                    startAccuracy = table.Column<double>(type: "double precision", nullable: true),
                    endLatitude = table.Column<double>(type: "double precision", nullable: true),
                    endLongitude = table.Column<double>(type: "double precision", nullable: true),
                    report = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_work_days", x => x.id);
                    table.ForeignKey(
                        name: "FK_work_days_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_work_days_users_userId",
                        column: x => x.userId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_work_days_companyId_date",
                table: "work_days",
                columns: new[] { "companyId", "date" });

            migrationBuilder.CreateIndex(
                name: "IX_work_days_userId_date",
                table: "work_days",
                columns: new[] { "userId", "date" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "work_days");

            migrationBuilder.DropColumn(
                name: "lateGraceMinutes",
                table: "company_settings");

            migrationBuilder.DropColumn(
                name: "workDaysMask",
                table: "company_settings");

            migrationBuilder.DropColumn(
                name: "workEnd",
                table: "company_settings");

            migrationBuilder.DropColumn(
                name: "workStart",
                table: "company_settings");
        }
    }
}
