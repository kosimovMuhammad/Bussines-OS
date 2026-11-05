using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Data;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BusinessOS.Tests.Unit;

// Simulates the webhook race: another delivery commits its row between this handler's checks and its
// SaveChanges. The unique index must turn that into "duplicate, skip" - never an exception, never a
// double insert, never a lost message.
public class InboundDedupeRaceTests
{
    // Runs `sql` once, just before the FIRST SaveChanges, on the same connection - i.e. "a concurrent
    // delivery committed first".
    private sealed class RaceOnce(string sql) : SaveChangesInterceptor
    {
        private bool fired;

        public int Fired => fired ? 1 : 0;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!fired)
            {
                fired = true;
                await eventData.Context!.Database.ExecuteSqlRawAsync(sql, cancellationToken);
            }

            return result;
        }
    }

    private const string RacingMessageSql = @"
        INSERT INTO communications (id, companyId, conversationId, channel, direction, content, providerMessageId, status, timestamp, isPinned)
        VALUES ('winner', 'co-1', 'conv-1', 4, 0, 'first', '777', 0, '2026-01-01 00:00:00', 0)";

    [Fact]
    public async Task MessageRace_ConcurrentDeliveryWinsTheInsert_DuplicateIsSkipped_ExactlyOneRow()
    {
        var race = new RaceOnce(RacingMessageSql);
        using var db = new TestDb(race);
        SeedConversation(db, "co-1", "conv-1");
        var detector = new SqliteUniqueViolationDetector();
        var attempts = 0;

        await InboundPersistence.RunAsync(async () =>
        {
            attempts++;
            // The handler's cheap fast path, then insert.
            if (await db.Context.Communications.AnyAsync(c => c.ProviderMessageId == "777"))
            {
                return true;
            }

            db.Context.Communications.Add(Msg("co-1", "conv-1", "777", "second"));
            return await InboundPersistence.TrySaveAsync(db.Context, detector, CancellationToken.None);
        }, NullLogger.Instance, "test");

        Assert.Equal(1, race.Fired);
        Assert.Equal(2, attempts); // 1st hit the unique violation, 2nd saw the winner and skipped
        Assert.Empty(db.Context.ChangeTracker.Entries()); // the failed insert left nothing half-tracked
        var row = Assert.Single(db.Context.Communications);
        Assert.Equal("winner", row.Id);
    }

    [Fact]
    public async Task TrySave_UniqueViolation_ReturnsFalse_AndRollsBackTheWholeUnitOfWork()
    {
        var race = new RaceOnce(RacingMessageSql);
        using var db = new TestDb(race);
        SeedConversation(db, "co-1", "conv-1");

        // A contact created in the same unit of work must NOT survive the failed save.
        db.Context.Contacts.Add(new Contact { CompanyId = "co-1", FirstName = "Ghost" });
        db.Context.Communications.Add(Msg("co-1", "conv-1", "777", "dup"));

        Assert.False(await InboundPersistence.TrySaveAsync(db.Context, new SqliteUniqueViolationDetector(), CancellationToken.None));
        Assert.Empty(db.Context.Contacts);
        Assert.Single(db.Context.Communications);
    }

    [Fact]
    public async Task TrySave_NonUniqueFailure_IsNotSwallowed()
    {
        using var db = new TestDb();
        SeedConversation(db, "co-1", "conv-1");
        var broken = Msg("co-1", "conv-1", "2", "x");
        broken.Content = null!; // NOT NULL violation, not a duplicate

        db.Context.Communications.Add(broken);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            InboundPersistence.TrySaveAsync(db.Context, new SqliteUniqueViolationDetector(), CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_PersistentConflict_GivesUpAfterTwoAttempts_WithoutThrowing()
    {
        var attempts = 0;
        await InboundPersistence.RunAsync(() => { attempts++; return Task.FromResult(false); }, NullLogger.Instance, "test");
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task TelegramFirstMessageRace_ChatLinkCreatedByConcurrentDelivery_MessageStillStoredOnce()
    {
        // Two "first messages" from a brand-new chat arrive together: both see no link, both insert
        // one; the unique (companyId, telegramAccountId, chatId) index makes the loser fail. The retry must find the
        // winner's link and store the message - not lose it, not throw, not duplicate the link.
        var race = new RaceOnce(@"
            INSERT INTO telegram_chat_links (id, companyId, telegramAccountId, chatId, telegramUserId, linkMethod, createdAt)
            VALUES ('winner-link', (SELECT id FROM companies LIMIT 1), (SELECT id FROM telegram_accounts LIMIT 1), 555, 9, 0, '2026-01-01 00:00:00')");
        using var db = new TestDb(race);
        var (account, notifier, service) = BuildTelegram(db);

        await service.ProcessWebhookAsync(account.WebhookSecret, Update);

        Assert.Equal(1, race.Fired);
        var link = Assert.Single(db.Context.TelegramChatLinks);
        Assert.Equal("winner-link", link.Id);
        Assert.NotNull(link.ContactId);
        var message = Assert.Single(db.Context.Communications);
        Assert.Equal("42", message.ProviderMessageId);
        Assert.Equal(link.ContactId, message.ContactId);
        Assert.Single(db.Context.Contacts);
        Assert.Single(notifier.Notified);
    }

    [Fact]
    public async Task TelegramRedelivery_SameUpdateTwice_StoresOnce_NotifiesOnce()
    {
        using var db = new TestDb();
        var (account, notifier, service) = BuildTelegram(db);

        await service.ProcessWebhookAsync(account.WebhookSecret, Update);
        await service.ProcessWebhookAsync(account.WebhookSecret, Update);

        Assert.Single(db.Context.Communications);
        Assert.Single(notifier.Notified);
    }

    // ---- detectors ----

    [Fact]
    public void NpgsqlDetector_RecognizesSqlState23505_EvenWhenWrapped()
    {
        var unique = new PostgresException("duplicate key", "ERROR", "ERROR", "23505");
        var detector = new NpgsqlUniqueViolationDetector();

        Assert.True(detector.IsUniqueViolation(unique));
        Assert.True(detector.IsUniqueViolation(new DbUpdateException("save failed", unique)));
        Assert.False(detector.IsUniqueViolation(new DbUpdateException("fk", new PostgresException("fk", "ERROR", "ERROR", "23503"))));
        Assert.False(detector.IsUniqueViolation(new InvalidOperationException("other")));
    }

    private const string Update =
        "{\"update_id\":1,\"message\":{\"message_id\":42,\"date\":1700000000,\"chat\":{\"id\":555,\"type\":\"private\"},\"from\":{\"id\":9,\"is_bot\":false,\"first_name\":\"Ali\"},\"text\":\"hello\"}}";

    private static (TelegramAccount Account, FakeRealtimeNotifier Notifier, TelegramService Service) BuildTelegram(TestDb db)
    {
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        var account = new TelegramAccount
        {
            CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = new FakeTokenCipher().Encrypt("t"), IsActive = true,
        };
        db.Context.TelegramAccounts.Add(account);
        db.Context.SaveChanges();
        var notifier = new FakeRealtimeNotifier();
        var service = new TelegramService(
            db.Context, new FakeTelegramApiClient(), new FakeTokenCipher(), new ConfigurationBuilder().Build(), notifier,
            new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
            NullLogger<TelegramService>.Instance, new SqliteUniqueViolationDetector());
        return (account, notifier, service);
    }


    [Fact]
    public async Task ConcurrentFirstNotes_LoserRetriesAndFindsTheWinnersConversation_NoteNotLost()
    {
        // channel 2 = ManualNote; the racing insert is the 'manual' conversation another request created first.
        var race = new RaceOnce(@"
            INSERT INTO conversations (id, companyId, contactId, channel, channelAccountId, externalThreadId, isArchived, createdAt)
            SELECT 'winner-conv', c.companyId, c.id, 2, 'manual', c.id, 0, '2026-01-01 00:00:00' FROM contacts c LIMIT 1");
        using var db = new TestDb(race);
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        var contact = new Contact { CompanyId = company.Id, FirstName = "A" };
        db.Context.Contacts.Add(contact);
        db.Context.SaveChanges();
        var service = new CommunicationsService(db.Context, new FakeRealtimeNotifier(), new SqliteUniqueViolationDetector());

        var dto = await service.CreateNoteAsync(company.Id, new BusinessOS.Application.ViewModels.Communications.CreateNoteRequest(contact.Id, "first note"));

        Assert.Equal(1, race.Fired);
        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal("winner-conv", conversation.Id);
        var note = Assert.Single(db.Context.Communications);
        Assert.Equal(dto.Id, note.Id);
        Assert.Equal("winner-conv", note.ConversationId);
        Assert.Equal(note.Id, conversation.LastMessageId);
    }

    private static void SeedConversation(TestDb db, string companyId, string conversationId)
    {
        db.Context.Companies.Add(new Company { Id = companyId, Name = "Acme" });
        db.Context.Conversations.Add(new Conversation
        {
            Id = conversationId, CompanyId = companyId, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "t",
        });
        db.Context.SaveChanges();
    }

    private static Communication Msg(string companyId, string conversationId, string providerId, string content) => new()
    {
        CompanyId = companyId, ConversationId = conversationId, Channel = CommunicationChannel.Telegram,
        Direction = CommunicationDirection.Inbound, Content = content, ProviderMessageId = providerId,
    };
}
