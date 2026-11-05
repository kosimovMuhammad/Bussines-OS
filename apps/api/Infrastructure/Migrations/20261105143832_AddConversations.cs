using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddConversations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_communications_providerMessageId",
                table: "communications");

            migrationBuilder.AddColumn<string>(
                name: "conversationId",
                table: "telegram_chat_links",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "conversationId",
                table: "instagram_conversation_links",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "conversationId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "deletedAt",
                table: "communications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "deletedByUserId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "deletedScope",
                table: "communications",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "deliveredAt",
                table: "communications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "editedAt",
                table: "communications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "errorCode",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "forwardedFromCommunicationId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "isPinned",
                table: "communications",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "pinnedAt",
                table: "communications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pinnedByUserId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "readAt",
                table: "communications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "replyToCommunicationId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "senderExternalId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "senderUserId",
                table: "communications",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "communication_edits",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    communicationId = table.Column<string>(type: "text", nullable: false),
                    previousContent = table.Column<string>(type: "text", nullable: false),
                    editedByUserId = table.Column<string>(type: "text", nullable: true),
                    editedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_communication_edits", x => x.id);
                    table.ForeignKey(
                        name: "FK_communication_edits_communications_communicationId",
                        column: x => x.communicationId,
                        principalTable: "communications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_communication_edits_users_editedByUserId",
                        column: x => x.editedByUserId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "conversations",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    contactId = table.Column<string>(type: "text", nullable: true),
                    channel = table.Column<int>(type: "integer", nullable: false),
                    channelAccountId = table.Column<string>(type: "text", nullable: false),
                    externalThreadId = table.Column<string>(type: "text", nullable: false),
                    lastMessageId = table.Column<string>(type: "text", nullable: true),
                    lastMessageAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    lastMessagePreview = table.Column<string>(type: "text", nullable: true),
                    assignedUserId = table.Column<string>(type: "text", nullable: true),
                    isArchived = table.Column<bool>(type: "boolean", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversations", x => x.id);
                    table.ForeignKey(
                        name: "FK_conversations_companies_companyId",
                        column: x => x.companyId,
                        principalTable: "companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_conversations_contacts_contactId",
                        column: x => x.contactId,
                        principalTable: "contacts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_conversations_users_assignedUserId",
                        column: x => x.assignedUserId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "message_attachments",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    communicationId = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<int>(type: "integer", nullable: false),
                    storageKey = table.Column<string>(type: "text", nullable: false),
                    mimeType = table.Column<string>(type: "text", nullable: false),
                    sizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    fileName = table.Column<string>(type: "text", nullable: true),
                    durationSec = table.Column<int>(type: "integer", nullable: true),
                    waveform = table.Column<string>(type: "text", nullable: true),
                    width = table.Column<int>(type: "integer", nullable: true),
                    height = table.Column<int>(type: "integer", nullable: true),
                    providerFileId = table.Column<string>(type: "text", nullable: true),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_attachments", x => x.id);
                    table.ForeignKey(
                        name: "FK_message_attachments_communications_communicationId",
                        column: x => x.communicationId,
                        principalTable: "communications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "message_hidden_for_users",
                columns: table => new
                {
                    communicationId = table.Column<string>(type: "text", nullable: false),
                    userId = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    hiddenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_hidden_for_users", x => new { x.communicationId, x.userId });
                    table.ForeignKey(
                        name: "FK_message_hidden_for_users_communications_communicationId",
                        column: x => x.communicationId,
                        principalTable: "communications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_message_hidden_for_users_users_userId",
                        column: x => x.userId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "message_reactions",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    communicationId = table.Column<string>(type: "text", nullable: false),
                    userId = table.Column<string>(type: "text", nullable: true),
                    externalSenderId = table.Column<string>(type: "text", nullable: true),
                    emoji = table.Column<string>(type: "text", nullable: false),
                    createdAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_reactions", x => x.id);
                    table.CheckConstraint("CK_message_reactions_one_reactor", "(\"userId\" IS NOT NULL) <> (\"externalSenderId\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_message_reactions_communications_communicationId",
                        column: x => x.communicationId,
                        principalTable: "communications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_message_reactions_users_userId",
                        column: x => x.userId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "conversation_read_states",
                columns: table => new
                {
                    conversationId = table.Column<string>(type: "text", nullable: false),
                    userId = table.Column<string>(type: "text", nullable: false),
                    companyId = table.Column<string>(type: "text", nullable: false),
                    lastReadMessageId = table.Column<string>(type: "text", nullable: true),
                    lastReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversation_read_states", x => new { x.conversationId, x.userId });
                    table.ForeignKey(
                        name: "FK_conversation_read_states_conversations_conversationId",
                        column: x => x.conversationId,
                        principalTable: "conversations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_conversation_read_states_users_userId",
                        column: x => x.userId,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_telegram_chat_links_conversationId",
                table: "telegram_chat_links",
                column: "conversationId");

            migrationBuilder.CreateIndex(
                name: "IX_instagram_conversation_links_conversationId",
                table: "instagram_conversation_links",
                column: "conversationId");

            migrationBuilder.CreateIndex(
                name: "IX_communications_conversationId_timestamp_id",
                table: "communications",
                columns: new[] { "conversationId", "timestamp", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_communications_deletedByUserId",
                table: "communications",
                column: "deletedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_communications_forwardedFromCommunicationId",
                table: "communications",
                column: "forwardedFromCommunicationId");

            migrationBuilder.CreateIndex(
                name: "IX_communications_pinnedByUserId",
                table: "communications",
                column: "pinnedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_communications_provider_message_unique",
                table: "communications",
                columns: new[] { "companyId", "channel", "conversationId", "providerMessageId" },
                unique: true,
                filter: "\"providerMessageId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_communications_providerMessageId",
                table: "communications",
                column: "providerMessageId");

            migrationBuilder.CreateIndex(
                name: "IX_communications_replyToCommunicationId",
                table: "communications",
                column: "replyToCommunicationId");

            migrationBuilder.CreateIndex(
                name: "IX_communications_senderUserId",
                table: "communications",
                column: "senderUserId");

            migrationBuilder.CreateIndex(
                name: "IX_communication_edits_communicationId",
                table: "communication_edits",
                column: "communicationId");

            migrationBuilder.CreateIndex(
                name: "IX_communication_edits_companyId",
                table: "communication_edits",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_communication_edits_editedByUserId",
                table: "communication_edits",
                column: "editedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_conversation_read_states_companyId_userId",
                table: "conversation_read_states",
                columns: new[] { "companyId", "userId" });

            migrationBuilder.CreateIndex(
                name: "IX_conversation_read_states_userId",
                table: "conversation_read_states",
                column: "userId");

            migrationBuilder.CreateIndex(
                name: "IX_conversations_assignedUserId",
                table: "conversations",
                column: "assignedUserId");

            migrationBuilder.CreateIndex(
                name: "IX_conversations_companyId_channel_channelAccountId_externalTh~",
                table: "conversations",
                columns: new[] { "companyId", "channel", "channelAccountId", "externalThreadId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_conversations_companyId_lastMessageAt",
                table: "conversations",
                columns: new[] { "companyId", "lastMessageAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_conversations_contactId",
                table: "conversations",
                column: "contactId");

            migrationBuilder.CreateIndex(
                name: "IX_message_attachments_communicationId",
                table: "message_attachments",
                column: "communicationId");

            migrationBuilder.CreateIndex(
                name: "IX_message_attachments_companyId",
                table: "message_attachments",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_message_hidden_for_users_companyId_userId",
                table: "message_hidden_for_users",
                columns: new[] { "companyId", "userId" });

            migrationBuilder.CreateIndex(
                name: "IX_message_hidden_for_users_userId",
                table: "message_hidden_for_users",
                column: "userId");

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_companyId",
                table: "message_reactions",
                column: "companyId");

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_external_unique",
                table: "message_reactions",
                columns: new[] { "communicationId", "externalSenderId", "emoji" },
                unique: true,
                filter: "\"externalSenderId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_user_unique",
                table: "message_reactions",
                columns: new[] { "communicationId", "userId", "emoji" },
                unique: true,
                filter: "\"userId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_userId",
                table: "message_reactions",
                column: "userId");

            migrationBuilder.AddForeignKey(
                name: "FK_communications_communications_forwardedFromCommunicationId",
                table: "communications",
                column: "forwardedFromCommunicationId",
                principalTable: "communications",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_communications_communications_replyToCommunicationId",
                table: "communications",
                column: "replyToCommunicationId",
                principalTable: "communications",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_communications_conversations_conversationId",
                table: "communications",
                column: "conversationId",
                principalTable: "conversations",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_communications_users_deletedByUserId",
                table: "communications",
                column: "deletedByUserId",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_communications_users_pinnedByUserId",
                table: "communications",
                column: "pinnedByUserId",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_communications_users_senderUserId",
                table: "communications",
                column: "senderUserId",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_instagram_conversation_links_conversations_conversationId",
                table: "instagram_conversation_links",
                column: "conversationId",
                principalTable: "conversations",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_telegram_chat_links_conversations_conversationId",
                table: "telegram_chat_links",
                column: "conversationId",
                principalTable: "conversations",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_communications_communications_forwardedFromCommunicationId",
                table: "communications");

            migrationBuilder.DropForeignKey(
                name: "FK_communications_communications_replyToCommunicationId",
                table: "communications");

            migrationBuilder.DropForeignKey(
                name: "FK_communications_conversations_conversationId",
                table: "communications");

            migrationBuilder.DropForeignKey(
                name: "FK_communications_users_deletedByUserId",
                table: "communications");

            migrationBuilder.DropForeignKey(
                name: "FK_communications_users_pinnedByUserId",
                table: "communications");

            migrationBuilder.DropForeignKey(
                name: "FK_communications_users_senderUserId",
                table: "communications");

            migrationBuilder.DropForeignKey(
                name: "FK_instagram_conversation_links_conversations_conversationId",
                table: "instagram_conversation_links");

            migrationBuilder.DropForeignKey(
                name: "FK_telegram_chat_links_conversations_conversationId",
                table: "telegram_chat_links");

            migrationBuilder.DropTable(
                name: "communication_edits");

            migrationBuilder.DropTable(
                name: "conversation_read_states");

            migrationBuilder.DropTable(
                name: "message_attachments");

            migrationBuilder.DropTable(
                name: "message_hidden_for_users");

            migrationBuilder.DropTable(
                name: "message_reactions");

            migrationBuilder.DropTable(
                name: "conversations");

            migrationBuilder.DropIndex(
                name: "IX_telegram_chat_links_conversationId",
                table: "telegram_chat_links");

            migrationBuilder.DropIndex(
                name: "IX_instagram_conversation_links_conversationId",
                table: "instagram_conversation_links");

            migrationBuilder.DropIndex(
                name: "IX_communications_conversationId_timestamp_id",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_deletedByUserId",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_forwardedFromCommunicationId",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_pinnedByUserId",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_provider_message_unique",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_providerMessageId",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_replyToCommunicationId",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_senderUserId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "conversationId",
                table: "telegram_chat_links");

            migrationBuilder.DropColumn(
                name: "conversationId",
                table: "instagram_conversation_links");

            migrationBuilder.DropColumn(
                name: "conversationId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "deletedAt",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "deletedByUserId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "deletedScope",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "deliveredAt",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "editedAt",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "errorCode",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "forwardedFromCommunicationId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "isPinned",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "pinnedAt",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "pinnedByUserId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "readAt",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "replyToCommunicationId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "senderExternalId",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "senderUserId",
                table: "communications");

            migrationBuilder.CreateIndex(
                name: "IX_communications_providerMessageId",
                table: "communications",
                column: "providerMessageId",
                unique: true);
        }
    }
}
