namespace BusinessOS.Infrastructure.Migrations;

// Marks contacts that the SYSTEM created from a Telegram/Instagram chat (link method AutoCreated = 3 / 2)
// as NameSource.Auto (1). Everything else stays Manual (0), so a real person's name is never replaced.
// Shared by the AddContactProfileFields migration (Postgres) and its unit test (SQLite). Idempotent.
public static class ContactNameSourceBackfillSql
{
    public static readonly string[] Statements =
    [
        """
        UPDATE contacts SET "nameSource" = 1
        WHERE "nameSource" = 0 AND id IN (
            SELECT l."contactId" FROM telegram_chat_links l WHERE l."contactId" IS NOT NULL AND l."linkMethod" = 3)
        """,
        """
        UPDATE contacts SET "nameSource" = 1
        WHERE "nameSource" = 0 AND id IN (
            SELECT l."contactId" FROM instagram_conversation_links l WHERE l."contactId" IS NOT NULL AND l."linkMethod" = 2)
        """,
    ];
}
