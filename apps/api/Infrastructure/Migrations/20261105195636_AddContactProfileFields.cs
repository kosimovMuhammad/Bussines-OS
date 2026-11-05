using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddContactProfileFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "avatarStorageKey",
                table: "conversations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "externalDisplayName",
                table: "conversations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "externalUsername",
                table: "conversations",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "isVerified",
                table: "conversations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "profileFetchAttempts",
                table: "conversations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "profileFetchedAt",
                table: "conversations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "profileNextAttemptAt",
                table: "conversations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "nameSource",
                table: "contacts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            foreach (var statement in ContactNameSourceBackfillSql.Statements)
            {
                migrationBuilder.Sql(statement);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "avatarStorageKey",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "externalDisplayName",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "externalUsername",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "isVerified",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "profileFetchAttempts",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "profileFetchedAt",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "profileNextAttemptAt",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "nameSource",
                table: "contacts");
        }
    }
}
