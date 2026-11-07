using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGroupedChatNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_notifications_userId",
                table: "notifications");

            migrationBuilder.AddColumn<string>(
                name: "avatarStorageKey",
                table: "notifications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "channel",
                table: "notifications",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "messageId",
                table: "notifications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "unreadCount",
                table: "notifications",
                type: "integer",
                nullable: false,
                defaultValue: 1);   // existing rows stand for one event each (EF's generated 0 would show "0 messages")

            migrationBuilder.AddColumn<DateTime>(
                name: "updatedAt",
                table: "notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_notifications_userId_relatedEntityId",
                table: "notifications",
                columns: new[] { "userId", "relatedEntityId" });

            migrationBuilder.CreateIndex(
                name: "IX_notifications_userId_relatedEntityType_relatedEntityId",
                table: "notifications",
                columns: new[] { "userId", "relatedEntityType", "relatedEntityId" },
                unique: true,
                filter: "\"isRead\" = false AND \"relatedEntityType\" = 'conversation'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_notifications_userId_relatedEntityId",
                table: "notifications");

            migrationBuilder.DropIndex(
                name: "IX_notifications_userId_relatedEntityType_relatedEntityId",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "avatarStorageKey",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "channel",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "messageId",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "unreadCount",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "updatedAt",
                table: "notifications");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_userId",
                table: "notifications",
                column: "userId");
        }
    }
}
