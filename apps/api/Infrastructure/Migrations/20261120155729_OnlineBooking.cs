using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OnlineBooking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "bookingPageId",
                table: "meetings",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "booking_pages",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    publicKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    location = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    color = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    staffUserIds = table.Column<List<string>>(type: "text[]", nullable: false),
                    slotMinutes = table.Column<int>(type: "integer", nullable: false),
                    minNoticeMinutes = table.Column<int>(type: "integer", nullable: false),
                    maxDaysAhead = table.Column<int>(type: "integer", nullable: false),
                    dayStart = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    dayEnd = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    createDeal = table.Column<bool>(type: "boolean", nullable: false),
                    tag = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    isActive = table.Column<bool>(type: "boolean", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_booking_pages", x => x.id);
                    table.ForeignKey(
                        name: "FK_booking_pages_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "booking_services",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    bookingPageId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    durationMinutes = table.Column<int>(type: "integer", nullable: false),
                    price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    sortOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_booking_services", x => x.id);
                    table.ForeignKey(
                        name: "FK_booking_services_booking_pages_bookingPageId",
                        column: x => x.bookingPageId,
                        principalTable: "booking_pages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_meetings_bookingPageId",
                table: "meetings",
                column: "bookingPageId");

            migrationBuilder.CreateIndex(
                name: "IX_booking_pages_companyId",
                table: "booking_pages",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_booking_pages_publicKey",
                table: "booking_pages",
                column: "publicKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_booking_services_bookingPageId",
                table: "booking_services",
                column: "bookingPageId");

            migrationBuilder.AddForeignKey(
                name: "FK_meetings_booking_pages_bookingPageId",
                table: "meetings",
                column: "bookingPageId",
                principalTable: "booking_pages",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_meetings_booking_pages_bookingPageId",
                table: "meetings");

            migrationBuilder.DropTable(
                name: "booking_services");

            migrationBuilder.DropTable(
                name: "booking_pages");

            migrationBuilder.DropIndex(
                name: "IX_meetings_bookingPageId",
                table: "meetings");

            migrationBuilder.DropColumn(
                name: "bookingPageId",
                table: "meetings");
        }
    }
}
