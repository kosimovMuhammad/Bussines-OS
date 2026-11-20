using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClientCompanies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "clientCompanyId",
                table: "contacts",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "client_companies",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    normalizedName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    taxId = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    phone = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    address = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    industry = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    notes = table.Column<string>(type: "text", nullable: true),
                    ownerId = table.Column<string>(type: "text", nullable: true),
                    isArchived = table.Column<bool>(type: "boolean", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_client_companies", x => x.id);
                    table.ForeignKey(
                        name: "FK_client_companies_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_client_companies_users_ownerId",
                        column: x => x.ownerId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_contacts_clientCompanyId",
                table: "contacts",
                column: "clientCompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_client_companies_companyId_normalizedName",
                table: "client_companies",
                columns: new[] { "companyId", "normalizedName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_client_companies_ownerId",
                table: "client_companies",
                column: "ownerId");

            migrationBuilder.AddForeignKey(
                name: "FK_contacts_client_companies_clientCompanyId",
                table: "contacts",
                column: "clientCompanyId",
                principalTable: "client_companies",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_contacts_client_companies_clientCompanyId",
                table: "contacts");

            migrationBuilder.DropTable(
                name: "client_companies");

            migrationBuilder.DropIndex(
                name: "IX_contacts_clientCompanyId",
                table: "contacts");

            migrationBuilder.DropColumn(
                name: "clientCompanyId",
                table: "contacts");
        }
    }
}
