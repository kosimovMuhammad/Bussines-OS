using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <summary>
    /// Data-only backfill: gives every pre-existing communication a Conversation and fills
    /// LastMessage*. Idempotent (see <see cref="ConversationBackfillSql"/>). Apply TOGETHER with
    /// AddConversations, and only after the conversation write paths are deployed.
    /// </summary>
    public partial class BackfillConversations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var statement in ConversationBackfillSql.Statements(ConversationBackfillSql.DialectFor(migrationBuilder.ActiveProvider)))
            {
                migrationBuilder.Sql(statement);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentionally empty. Rolling back AddConversations drops the conversations table and the
            // new columns; this step only populated them.
        }
    }
}
