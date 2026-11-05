using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MakeConversationIdRequired : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Fail fast, never guess: a message without a conversation cannot be placed (the backfill leaves
            // contact-less communications unassigned). Nothing is changed or deleted if any exist.
            if (migrationBuilder.ActiveProvider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("""
                    DO $$
                    BEGIN
                        IF EXISTS (SELECT 1 FROM communications WHERE "conversationId" IS NULL) THEN
                            RAISE EXCEPTION 'MakeConversationIdRequired aborted: % communications have no conversationId. Fix or assign them first.',
                                (SELECT count(*) FROM communications WHERE "conversationId" IS NULL);
                        END IF;
                    END $$;
                    """);
            }

            migrationBuilder.AlterColumn<string>(
                name: "conversationId",
                table: "communications",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "conversationId",
                table: "communications",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");
        }
    }
}
