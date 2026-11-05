namespace BusinessOS.Infrastructure.Migrations;

// Shared by the TelegramChatLinkPerBot migration (Postgres) and its unit test (SQLite): plain portable SQL.
// Only touches rows still carrying the 'legacy' placeholder, so re-running changes nothing.
public static class TelegramChatLinkBackfillSql
{
    public const string Statement = """
        UPDATE telegram_chat_links
        SET "telegramAccountId" = COALESCE(
            (SELECT c."channelAccountId" FROM conversations c
             WHERE c.id = telegram_chat_links."conversationId" AND c."companyId" = telegram_chat_links."companyId"
               AND EXISTS (SELECT 1 FROM telegram_accounts a WHERE a.id = c."channelAccountId" AND a."companyId" = telegram_chat_links."companyId")),
            (SELECT a.id FROM telegram_accounts a WHERE a."companyId" = telegram_chat_links."companyId"
             ORDER BY a."isActive" DESC, a."createdAt", a.id LIMIT 1),
            'legacy')
        WHERE "telegramAccountId" = 'legacy'
        """;
}
