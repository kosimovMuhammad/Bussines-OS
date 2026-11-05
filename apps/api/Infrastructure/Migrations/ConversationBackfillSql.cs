using System.Text;

namespace BusinessOS.Infrastructure.Migrations;

public enum BackfillDialect
{
    Postgres,
    Sqlite,
}

// Data-only backfill that gives every pre-existing communication a Conversation.
//
//   * Pure SQL, one portable text per statement, with three tiny dialect fragments (uuid, digit
//     stripping, nothing else). The same statements run in the migration (Postgres) and in the unit
//     tests (SQLite), so the logic the tests prove is the logic that ships.
//   * IDEMPOTENT: every INSERT is guarded by NOT EXISTS on the target's natural key, every UPDATE by
//     "... IS NULL". Re-running changes nothing.
//   * Never deletes or rewrites message content; only fills the new nullable columns and creates
//     conversations rows.
//   * Tenant-safe: every join and subquery is constrained by companyId.
//
// Mapping (see the design notes in the PR / commit message):
//   Telegram / Instagram : one conversation per existing chat link (incl. unlinked links, which keep
//                          their LastMessagePreview). account = the company's oldest ACTIVE bot/account
//                          (the legacy link table does not record which one received the chat).
//   everything else      : one conversation per (companyId, contactId, channel) that has messages.
//                            WhatsApp : thread = canonical phone (same rules as
//                                       WhatsAppPhoneNumberNormalizer), account = company's WhatsApp account
//                            Email    : thread = lower-cased contact email, account = 'legacy'
//                            Note/Call: thread = contactId, account = 'manual'
//   Collisions (two contacts with the same canonical phone/email) NEVER fail the migration: the oldest
//   contact (by createdAt - the same rule the runtime uses to pick a contact by phone) keeps the
//   natural thread id, the others get 'legacy:{contactId}'.
//   Communications without a contact cannot be grouped and are left with ConversationId NULL; the
//   later NOT NULL migration fails fast on them instead of guessing.
public static class ConversationBackfillSql
{
    public static BackfillDialect DialectFor(string? activeProvider) =>
        activeProvider is not null && activeProvider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            ? BackfillDialect.Sqlite
            : BackfillDialect.Postgres;

    // Channel ints (CommunicationChannel is stored as int, append-only): Whatsapp 0, Email 1,
    // ManualNote 2, PhoneCall 3, Telegram 4, Instagram 5.
    public static IReadOnlyList<string> Statements(BackfillDialect dialect)
    {
        var uuid = dialect == BackfillDialect.Postgres ? "gen_random_uuid()::text" : "lower(hex(randomblob(16)))";

        return
        [
            // 1. Telegram: a conversation per chat link.
            $"""
            INSERT INTO conversations (id, "companyId", "contactId", channel, "channelAccountId", "externalThreadId", "lastMessagePreview", "isArchived", "createdAt")
            SELECT {uuid}, l."companyId", l."contactId", 4, COALESCE({AccountOf("telegram_accounts", "l")}, 'legacy'),
                   CAST(l."chatId" AS TEXT), l."lastMessagePreview", false, l."createdAt"
            FROM telegram_chat_links l
            WHERE NOT EXISTS (
                SELECT 1 FROM conversations x
                WHERE x."companyId" = l."companyId" AND x.channel = 4
                  AND x."channelAccountId" = COALESCE({AccountOf("telegram_accounts", "l")}, 'legacy')
                  AND x."externalThreadId" = CAST(l."chatId" AS TEXT))
            """,

            // 2. Instagram: a conversation per conversation link (thread = Instagram-scoped id).
            $"""
            INSERT INTO conversations (id, "companyId", "contactId", channel, "channelAccountId", "externalThreadId", "lastMessagePreview", "isArchived", "createdAt")
            SELECT {uuid}, l."companyId", l."contactId", 5, COALESCE({AccountOf("instagram_accounts", "l")}, 'legacy'),
                   l."instagramScopedId", l."lastMessagePreview", false, l."createdAt"
            FROM instagram_conversation_links l
            WHERE NOT EXISTS (
                SELECT 1 FROM conversations x
                WHERE x."companyId" = l."companyId" AND x.channel = 5
                  AND x."channelAccountId" = COALESCE({AccountOf("instagram_accounts", "l")}, 'legacy')
                  AND x."externalThreadId" = l."instagramScopedId")
            """,

            // 3. Everything else (WhatsApp, Email, notes, calls, and Telegram/Instagram contacts that
            //    have messages but no link): one conversation per (company, contact, channel) group that
            //    still has no conversation. rn de-duplicates the natural thread id inside the statement.
            $"""
            INSERT INTO conversations (id, "companyId", "contactId", channel, "channelAccountId", "externalThreadId", "isArchived", "createdAt")
            SELECT {uuid}, t."companyId", t."contactId", t.channel, t.acct,
                   CASE WHEN t.rn = 1 AND t.cand <> '' AND NOT EXISTS (
                            SELECT 1 FROM conversations x
                            WHERE x."companyId" = t."companyId" AND x.channel = t.channel
                              AND x."channelAccountId" = t.acct AND x."externalThreadId" = t.cand)
                        THEN t.cand
                        ELSE 'legacy:' || t."contactId" END,
                   false, t."firstTs"
            FROM (
                SELECT g."companyId", g."contactId", g.channel, g."firstTs", g."contactCreatedAt", g.acct, g.cand,
                       ROW_NUMBER() OVER (PARTITION BY g."companyId", g.channel, g.acct, g.cand ORDER BY g."contactCreatedAt", g."firstTs", g."contactId") AS rn
                FROM (
                    SELECT c."companyId", c."contactId", c.channel, MIN(c."timestamp") AS "firstTs", MIN(k."createdAt") AS "contactCreatedAt",
                           CASE c.channel
                               WHEN 0 THEN COALESCE({AccountOf("whatsapp_accounts", "c")}, 'legacy')
                               WHEN 2 THEN 'manual'
                               WHEN 3 THEN 'manual'
                               WHEN 4 THEN COALESCE({AccountOf("telegram_accounts", "c")}, 'legacy')
                               WHEN 5 THEN COALESCE({AccountOf("instagram_accounts", "c")}, 'legacy')
                               ELSE 'legacy' END AS acct,
                           CASE c.channel
                               WHEN 0 THEN {CanonicalPhone("k.phone", dialect)}
                               WHEN 1 THEN LOWER(COALESCE(k.email, ''))
                               WHEN 2 THEN c."contactId"
                               WHEN 3 THEN c."contactId"
                               ELSE '' END AS cand
                    FROM communications c
                    JOIN contacts k ON k.id = c."contactId" AND k."companyId" = c."companyId"
                    WHERE c."conversationId" IS NULL AND c."contactId" IS NOT NULL
                      AND NOT EXISTS (
                          SELECT 1 FROM conversations x
                          WHERE x."companyId" = c."companyId" AND x."contactId" = c."contactId" AND x.channel = c.channel)
                    GROUP BY c."companyId", c."contactId", c.channel, k.phone, k.email
                ) g
            ) t
            """,

            // 4. Point the legacy link tables at their conversation.
            $"""
            UPDATE telegram_chat_links SET "conversationId" = (
                SELECT x.id FROM conversations x
                WHERE x."companyId" = telegram_chat_links."companyId" AND x.channel = 4
                  AND x."channelAccountId" = COALESCE({AccountOf("telegram_accounts", "telegram_chat_links")}, 'legacy')
                  AND x."externalThreadId" = CAST(telegram_chat_links."chatId" AS TEXT))
            WHERE "conversationId" IS NULL
            """,
            $"""
            UPDATE instagram_conversation_links SET "conversationId" = (
                SELECT x.id FROM conversations x
                WHERE x."companyId" = instagram_conversation_links."companyId" AND x.channel = 5
                  AND x."channelAccountId" = COALESCE({AccountOf("instagram_accounts", "instagram_conversation_links")}, 'legacy')
                  AND x."externalThreadId" = instagram_conversation_links."instagramScopedId")
            WHERE "conversationId" IS NULL
            """,

            // 5. Attach every communication to the (oldest) conversation of its contact + channel.
            //    A contact linked to several chats of one channel lands in the oldest one: legacy
            //    messages do not record which chat they belonged to.
            """
            UPDATE communications SET "conversationId" = (
                SELECT x.id FROM conversations x
                WHERE x."companyId" = communications."companyId" AND x."contactId" = communications."contactId"
                  AND x.channel = communications.channel
                ORDER BY x."createdAt", x.id
                LIMIT 1)
            WHERE "conversationId" IS NULL AND "contactId" IS NOT NULL
            """,

            // 6. LastMessage* from each conversation's newest message (same preview rule as
            //    InboundMessagePreview: trimmed, 120 chars + ellipsis).
            """
            UPDATE conversations SET
                "lastMessageId" = (SELECT m.id FROM communications m WHERE m."conversationId" = conversations.id ORDER BY m."timestamp" DESC, m.id DESC LIMIT 1),
                "lastMessageAt" = (SELECT m."timestamp" FROM communications m WHERE m."conversationId" = conversations.id ORDER BY m."timestamp" DESC, m.id DESC LIMIT 1),
                "lastMessagePreview" = (SELECT CASE WHEN LENGTH(TRIM(m.content)) > 120 THEN SUBSTR(TRIM(m.content), 1, 120) || '…' ELSE TRIM(m.content) END
                                        FROM communications m WHERE m."conversationId" = conversations.id ORDER BY m."timestamp" DESC, m.id DESC LIMIT 1)
            WHERE "lastMessageId" IS NULL
              AND EXISTS (SELECT 1 FROM communications m WHERE m."conversationId" = conversations.id)
            """,
        ];
    }

    // The company's oldest ACTIVE account (inactive ones only if nothing else exists). `outer` is the
    // alias/table whose companyId is matched, so the subquery is always tenant-scoped.
    private static string AccountOf(string accountTable, string outer) =>
        $"(SELECT a.id FROM {accountTable} a WHERE a.\"companyId\" = {outer}.\"companyId\" ORDER BY a.\"isActive\" DESC, a.\"createdAt\", a.id LIMIT 1)";

    // Same canonical form as WhatsAppPhoneNumberNormalizer.NormalizeForMatching: digits only; drop a
    // leading international "00"; Tajik "99200…" -> "992…"; a bare 9-digit local number gets "992".
    private static string CanonicalPhone(string column, BackfillDialect dialect)
    {
        var d0 = DigitsOnly(column, dialect);
        var d1 = $"(CASE WHEN SUBSTR({d0}, 1, 2) = '00' THEN SUBSTR({d0}, 3) ELSE {d0} END)";
        return $"""
            (CASE WHEN SUBSTR({d1}, 1, 5) = '99200' THEN '992' || SUBSTR({d1}, 6)
                  WHEN SUBSTR({d1}, 1, 3) <> '992' AND LENGTH({d1}) = 9 THEN '992' || {d1}
                  ELSE {d1} END)
            """;
    }

    private static string DigitsOnly(string column, BackfillDialect dialect)
    {
        if (dialect == BackfillDialect.Postgres)
        {
            return $"regexp_replace(COALESCE({column}, ''), '\\D', '', 'g')";
        }

        // SQLite has no regex: strip the separators people actually type.
        var expression = new StringBuilder($"COALESCE({column}, '')");
        foreach (var separator in new[] { " ", "-", "+", "(", ")", ".", "/" })
        {
            expression.Insert(0, "REPLACE(").Append($", '{separator}', '')");
        }

        return expression.ToString();
    }
}
