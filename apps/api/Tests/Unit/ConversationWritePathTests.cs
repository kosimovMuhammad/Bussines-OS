using System.Text.Json;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Email;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Realtime;
using BusinessOS.Tests.TestSupport;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Every place that stores a message must also find-or-create its Conversation and advance
// LastMessage* in the SAME SaveChanges (one transaction).
public class ConversationWritePathTests
{
    // ---------------------------------------------------------------- Telegram

    [Fact]
    public async Task TelegramInbound_CreatesConversationOnTheReceivingBot_AndKeepsLastMessageCurrent()
    {
        using var db = new TestDb();
        var (company, bot, service, notifier) = Telegram(db);

        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(1, 555, "hello", date: 1700000000));
        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(2, 555, "second", date: 1700000100));

        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal((company.Id, CommunicationChannel.Telegram, bot.Id, "555"), (conversation.CompanyId, conversation.Channel, conversation.ChannelAccountId, conversation.ExternalThreadId));
        Assert.NotNull(conversation.ContactId);
        var messages = db.Context.Communications.OrderBy(c => c.Timestamp).ToList();
        Assert.All(messages, m => Assert.Equal(conversation.Id, m.ConversationId));
        Assert.Equal(messages[1].Id, conversation.LastMessageId);
        Assert.Equal("second", conversation.LastMessagePreview);
        Assert.Equal(messages[1].Timestamp, conversation.LastMessageAt);
        Assert.Equal(conversation.Id, Assert.Single(db.Context.TelegramChatLinks).ConversationId);
        Assert.Equal("9", messages[0].SenderExternalId);
        Assert.Equal(2, notifier.Notified.Count);
    }

    [Fact]
    public async Task TelegramInbound_UsesTheBotThatReceivedTheWebhook_NotTheOldestOne()
    {
        // Q3: a legacy/backfilled conversation sits on the OLDEST bot; a message arriving on a second bot
        // must land in a conversation of THAT bot.
        using var db = new TestDb();
        var (company, oldBot, _, _) = Telegram(db);
        var newBot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "second", EncryptedBotToken = "x" });
        var service = TelegramService(db, new FakeRealtimeNotifier());

        await service.ProcessWebhookAsync(oldBot.WebhookSecret, Update(1, 555, "via old bot"));
        await service.ProcessWebhookAsync(newBot.WebhookSecret, Update(2, 555, "via new bot"));

        var conversations = db.Context.Conversations.OrderBy(c => c.CreatedAt).ToList();
        Assert.Equal(2, conversations.Count);
        Assert.Equal(oldBot.Id, conversations[0].ChannelAccountId);
        Assert.Equal(newBot.Id, conversations[1].ChannelAccountId);
        Assert.Equal("via new bot", conversations[1].LastMessagePreview);
        // One chat link PER BOT: the same Telegram user on two bots is two separate threads.
        var links = db.Context.TelegramChatLinks.ToList();
        Assert.Equal(2, links.Count);
        Assert.Equal(conversations[1].Id, links.Single(l => l.TelegramAccountId == newBot.Id).ConversationId);
        Assert.Equal(conversations[0].Id, links.Single(l => l.TelegramAccountId == oldBot.Id).ConversationId);
    }

    [Fact]
    public async Task TelegramOutbound_ReusesTheLinksConversation_AndRecordsFailedSendsToo()
    {
        using var db = new TestDb();
        var (company, bot, inbound, _) = Telegram(db);
        await inbound.ProcessWebhookAsync(bot.WebhookSecret, Update(1, 555, "hi"));
        var contactId = db.Context.TelegramChatLinks.Single().ContactId!;
        var client = new FakeTelegramApiClient { NextMessageId = 900 };
        var service = TelegramService(db, new FakeRealtimeNotifier(), client);

        await service.SendAsync(company.Id, new SendTelegramMessageRequest(contactId, "our reply"));
        client.NextSendException = new InvalidOperationException("boom");
        await Assert.ThrowsAnyAsync<Exception>(() => service.SendAsync(company.Id, new SendTelegramMessageRequest(contactId, "this one fails")));

        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal(3, db.Context.Communications.Count(c => c.ConversationId == conversation.Id));
        Assert.Equal("this one fails", conversation.LastMessagePreview);
        var failed = db.Context.Communications.Single(c => c.Content == "this one fails");
        Assert.Equal(CommunicationStatus.Failed, failed.Status);
        Assert.Equal(failed.Id, conversation.LastMessageId);
    }

    [Fact]
    public async Task TelegramLinkedLater_ConversationAndItsHistoryFollowTheLink()
    {
        using var db = new TestDb();
        var (company, bot, service, _) = Telegram(db);
        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(1, 555, "hi"));
        var autoContactId = db.Context.TelegramChatLinks.Single().ContactId;
        var real = db.Add(new Contact { CompanyId = company.Id, FirstName = "Real" });
        var link = db.Context.TelegramChatLinks.Single();

        await service.LinkChatToContactAsync(company.Id, link.Id, new LinkTelegramChatToContactRequest(real.Id));

        db.Context.ChangeTracker.Clear();
        var conversation = db.Context.Conversations.Single();
        Assert.Equal(real.Id, conversation.ContactId);
        Assert.NotEqual(autoContactId, conversation.ContactId);
        Assert.All(db.Context.Communications, m => Assert.Equal(real.Id, m.ContactId));
    }

    [Fact]
    public async Task TelegramInboundRace_ConcurrentDeliveryAlreadyStoredTheMessage_IsSkippedByTheDatabaseIndex()
    {
        // The new (company, channel, conversation, providerMessageId) index is what makes the dedupe
        // race-safe for real, now that messages carry a ConversationId.
        var race = new RaceOnce(@"
            INSERT INTO communications (id, companyId, conversationId, contactId, channel, direction, content, providerMessageId, status, timestamp, isPinned)
            SELECT 'winner', companyId, id, contactId, 4, 0, 'first copy', '77', 0, '2026-01-01 00:00:00', 0 FROM conversations LIMIT 1");
        using var db = new TestDb(race);
        var (company, bot, service, notifier) = Telegram(db);
        // Pre-existing conversation + link so the racing insert has a conversation to point at.
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Ali" });
        var conversation = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "555" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = contact.Id, ChatId = 555, TelegramUserId = 9, ConversationId = conversation.Id });

        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(77, 555, "second copy"));

        Assert.Equal(1, race.Fired);
        var stored = Assert.Single(db.Context.Communications);
        Assert.Equal("winner", stored.Id);
        Assert.Empty(notifier.Notified); // we were the duplicate: no second notification
    }

    [Fact]
    public async Task TelegramInboundRace_OtherDeliveryCreatedTheSameConversationFirst_MessageStillStored()
    {
        var race = new RaceOnce(@"
            INSERT INTO conversations (id, companyId, channel, channelAccountId, externalThreadId, isArchived, createdAt)
            SELECT 'winner-conv', companyId, 4, id, '555', 0, '2026-01-01 00:00:00' FROM telegram_accounts LIMIT 1");
        using var db = new TestDb(race);
        var (_, bot, service, notifier) = Telegram(db);

        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(1, 555, "hello"));

        Assert.Equal(1, race.Fired);
        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal("winner-conv", conversation.Id);
        Assert.Equal(conversation.Id, Assert.Single(db.Context.Communications).ConversationId);
        Assert.Equal("hello", conversation.LastMessagePreview);
        Assert.NotNull(conversation.ContactId);
        Assert.Single(notifier.Notified);
    }

    [Fact]
    public async Task TelegramOutboundRace_TwoFirstSendsCreateTheSameConversation_LoserStillRecordsItsMessage()
    {
        var race = new RaceOnce(@"
            INSERT INTO conversations (id, companyId, channel, channelAccountId, externalThreadId, isArchived, createdAt)
            SELECT 'winner-conv', companyId, 4, id, '555', 0, '2026-01-01 00:00:00' FROM telegram_accounts LIMIT 1");
        using var db = new TestDb(race);
        var (company, bot, _, _) = Telegram(db);
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Ali" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = contact.Id, ChatId = 555, TelegramUserId = 9 });
        var client = new FakeTelegramApiClient();
        var service = TelegramService(db, new FakeRealtimeNotifier(), client);

        await service.SendAsync(company.Id, new SendTelegramMessageRequest(contact.Id, "welcome"));

        Assert.Equal(1, race.Fired);
        Assert.Single(client.SentMessages);                       // the provider was called exactly once
        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal("winner-conv", conversation.Id);
        var message = Assert.Single(db.Context.Communications);   // ...and the record was not lost
        Assert.Equal(conversation.Id, message.ConversationId);
        Assert.Equal(message.Id, conversation.LastMessageId);
        Assert.Equal(contact.Id, conversation.ContactId);
    }

    // ---------------------------------------------------------------- WhatsApp

    [Fact]
    public async Task WhatsAppInbound_PhoneVariantsShareOneConversation_OnTheCanonicalPhone()
    {
        using var db = new TestDb();
        var (company, account, service) = WhatsApp(db);
        db.Add(new Contact { CompanyId = company.Id, FirstName = "Jamshed", Phone = "+992 90 000 0001" });

        await service.ProcessIncomingMessageAsync(Wa("w1", "992900000001", "one"));
        await service.ProcessIncomingMessageAsync(Wa("w2", "992900000001", "two", DateTime.UtcNow.AddMinutes(1)));

        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal((CommunicationChannel.Whatsapp, account.Id, "992900000001"), (conversation.Channel, conversation.ChannelAccountId, conversation.ExternalThreadId));
        Assert.Equal(2, db.Context.Communications.Count(c => c.ConversationId == conversation.Id));
        Assert.Equal("two", conversation.LastMessagePreview);
        Assert.Single(db.Context.Contacts);
    }

    [Fact]
    public async Task WhatsAppInbound_AdoptsTheBackfilledLegacyConversation_InsteadOfStartingASecond()
    {
        using var db = new TestDb();
        var (company, _, service) = WhatsApp(db);
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Jamshed", Phone = "+992900000001" });
        var legacy = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = "legacy", ExternalThreadId = "legacy:" + contact.Id });

        await service.ProcessIncomingMessageAsync(Wa("w1", "992900000001", "hi"));

        Assert.Equal(legacy.Id, Assert.Single(db.Context.Conversations).Id);
        Assert.Equal(legacy.Id, Assert.Single(db.Context.Communications).ConversationId);
    }

    [Fact]
    public async Task WhatsAppOutbound_ForADuplicateContact_NeverLandsInTheOtherContactsConversation()
    {
        using var db = new TestDb();
        var (company, account, service) = WhatsApp(db);
        var older = db.Add(new Contact { CompanyId = company.Id, FirstName = "Old", Phone = "+992900000001", CreatedAt = DateTime.UtcNow.AddDays(-3) });
        var newer = db.Add(new Contact { CompanyId = company.Id, FirstName = "New", Phone = "00992900000001" });

        await service.ProcessIncomingMessageAsync(Wa("w1", "992900000001", "hello"));   // -> oldest contact
        await service.SendAsync(company.Id, new SendWhatsAppRequest(newer.Id, "hi newer"));

        var conversations = db.Context.Conversations.OrderBy(c => c.CreatedAt).ToList();
        Assert.Equal(2, conversations.Count);
        Assert.Equal((older.Id, "992900000001"), (conversations[0].ContactId, conversations[0].ExternalThreadId));
        Assert.Equal((newer.Id, "legacy:" + newer.Id), (conversations[1].ContactId, conversations[1].ExternalThreadId));
        Assert.All(db.Context.Communications, m => Assert.Equal(m.ContactId, conversations.Single(c => c.Id == m.ConversationId).ContactId));
        Assert.Equal(account.Id, conversations[1].ChannelAccountId);
    }

    // ---------------------------------------------------------------- Instagram

    [Fact]
    public async Task InstagramInbound_TwoEventsFromANewSenderInOnePayload_ShareOneConversation()
    {
        using var db = new TestDb();
        var (company, account) = (db.Add(new Company { Name = "Acme" }), (InstagramAccount?)null);
        account = db.Add(new InstagramAccount { CompanyId = company.Id, InstagramBusinessAccountId = "ig-biz", Username = "shop", EncryptedAccessToken = "x" });
        var service = InstagramService(db);

        await service.ProcessWebhookAsync(InstagramPayload("ig-biz", "igsid-1", ("m1", "first", 1700000000000), ("m2", "second", 1700000001000)));

        var conversation = Assert.Single(db.Context.Conversations);
        Assert.Equal((CommunicationChannel.Instagram, account.Id, "igsid-1"), (conversation.Channel, conversation.ChannelAccountId, conversation.ExternalThreadId));
        Assert.Equal(2, db.Context.Communications.Count(c => c.ConversationId == conversation.Id));
        Assert.Equal("second", conversation.LastMessagePreview);
        Assert.Equal(conversation.Id, Assert.Single(db.Context.InstagramConversationLinks).ConversationId);
    }

    [Fact]
    public async Task InstagramLinkedLater_UnlinkedConversationGetsItsContact_AndPreviewBecomesHistory()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var account = db.Add(new InstagramAccount { CompanyId = company.Id, InstagramBusinessAccountId = "ig-biz", Username = "shop", EncryptedAccessToken = "x" });
        var conversation = db.Add(new Conversation { CompanyId = company.Id, ContactId = null, Channel = CommunicationChannel.Instagram, ChannelAccountId = account.Id, ExternalThreadId = "igsid-1", LastMessagePreview = "Hi, price?" });
        var link = db.Add(new InstagramConversationLink { CompanyId = company.Id, InstagramScopedId = "igsid-1", ConversationId = conversation.Id, LastMessagePreview = "Hi, price?" });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Zarina" });
        var service = InstagramService(db);

        await service.LinkConversationToContactAsync(company.Id, link.Id, new LinkInstagramConversationToContactRequest(contact.Id));

        db.Context.ChangeTracker.Clear();
        var reloaded = db.Context.Conversations.Single();
        Assert.Equal(contact.Id, reloaded.ContactId);                     // from now on normal branch scoping applies
        var message = Assert.Single(db.Context.Communications);
        Assert.Equal(reloaded.Id, message.ConversationId);
        Assert.Equal(contact.Id, message.ContactId);
        Assert.Equal(message.Id, reloaded.LastMessageId);
    }

    // ---------------------------------------------------------------- Email + notes

    [Fact]
    public async Task EmailSend_UsesTheConnectionAndLowercasedAddress_AndAdoptsALegacyConversation()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var user = db.Add(new User { CompanyId = company.Id, Name = "Sender", Email = "s@acme.tj" });
        var connection = db.Add(new OAuthConnection { CompanyId = company.Id, UserId = user.Id, Provider = OAuthProvider.Google, EncryptedAccessToken = new FakeTokenCipher().Encrypt("t") });
        var fresh = db.Add(new Contact { CompanyId = company.Id, FirstName = "A", Email = "Client@Example.com" });
        var withLegacy = db.Add(new Contact { CompanyId = company.Id, FirstName = "B", Email = "b@example.com" });
        var legacy = db.Add(new Conversation { CompanyId = company.Id, ContactId = withLegacy.Id, Channel = CommunicationChannel.Email, ChannelAccountId = "legacy", ExternalThreadId = "b@example.com" });
        var service = new EmailService(db.Context, new FakeGmailClient(), new FakeOutlookClient(), new FakeOAuthStateService(), new FakeTokenCipher(), NullLogger<EmailService>.Instance, new SqliteUniqueViolationDetector());

        await service.SendAsync(company.Id, user.Id, new SendEmailRequest(fresh.Id, "Hello", "Body"));
        await service.SendAsync(company.Id, user.Id, new SendEmailRequest(withLegacy.Id, "Hello", "Body"));

        var created = db.Context.Conversations.Single(c => c.ContactId == fresh.Id);
        Assert.Equal((connection.Id, "client@example.com"), (created.ChannelAccountId, created.ExternalThreadId));
        Assert.Equal(2, db.Context.Conversations.Count());
        Assert.Equal(legacy.Id, db.Context.Communications.Single(c => c.ContactId == withLegacy.Id).ConversationId);
        Assert.All(db.Context.Communications, m => Assert.Equal(user.Id, m.SenderUserId));
        Assert.Contains("Hello", created.LastMessagePreview);
    }

    [Fact]
    public async Task Notes_ShareOneManualConversationPerContact()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "A" });
        var other = db.Add(new Contact { CompanyId = company.Id, FirstName = "B" });
        var service = new CommunicationsService(db.Context, new FakeRealtimeNotifier(), new SqliteUniqueViolationDetector());

        await service.CreateNoteAsync(company.Id, new CreateNoteRequest(contact.Id, "first"));
        var second = await service.CreateNoteAsync(company.Id, new CreateNoteRequest(contact.Id, "second"));
        await service.CreateNoteAsync(company.Id, new CreateNoteRequest(other.Id, "other"));

        var conversations = db.Context.Conversations.ToList();
        Assert.Equal(2, conversations.Count);
        var mine = conversations.Single(c => c.ContactId == contact.Id);
        Assert.Equal((ConversationWriter.ManualAccount, contact.Id), (mine.ChannelAccountId, mine.ExternalThreadId));
        Assert.Equal(2, db.Context.Communications.Count(c => c.ConversationId == mine.Id));
        Assert.Equal(second.Id, mine.LastMessageId);
        Assert.Equal("second", mine.LastMessagePreview);
    }

    // ---------------------------------------------------------------- invariants

    [Fact]
    public void Record_NeverRewindsLastMessage_WhenAnOlderMessageArrivesLate()
    {
        var conversation = new Conversation();
        var newest = new Communication { Content = "newest", Timestamp = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) };
        var late = new Communication { Content = "late", Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

        ConversationWriter.Record(conversation, newest);
        ConversationWriter.Record(conversation, late);

        Assert.Equal(newest.Id, conversation.LastMessageId);
        Assert.Equal("newest", conversation.LastMessagePreview);
        Assert.Equal(conversation.Id, late.ConversationId); // still attached
    }

    [Fact]
    public async Task SameThreadInTwoCompanies_NeverShareAConversation()
    {
        using var db = new TestDb();
        var a = db.Add(new Company { Name = "A" });
        var b = db.Add(new Company { Name = "B" });
        var contactA = db.Add(new Contact { CompanyId = a.Id, FirstName = "x" });
        var contactB = db.Add(new Contact { CompanyId = b.Id, FirstName = "y" });

        var convA = await ConversationWriter.FindOrAddAsync(db.Context, a.Id, CommunicationChannel.Telegram, "acct", "555", contactA.Id, false, default);
        await db.Context.SaveChangesAsync();
        var convB = await ConversationWriter.FindOrAddAsync(db.Context, b.Id, CommunicationChannel.Telegram, "acct", "555", contactB.Id, false, default);
        await db.Context.SaveChangesAsync();

        Assert.NotEqual(convA.Id, convB.Id);
        Assert.Equal(a.Id, convA.CompanyId);
        Assert.Equal(b.Id, convB.CompanyId);
    }

    [Fact]
    public async Task UnlinkedConversation_StaysFindable_EvenForARoleThatCannotSeeIt()
    {
        // The write path must find an owner/admin-only (unlinked) conversation even while a Sales user is
        // the current tenant user - otherwise it would try to insert a duplicate and hit the unique index.
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "A" });
        var unlinked = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "acct", ExternalThreadId = "555" });
        db.TenantContext.Set(company.Id, Role.Sales, null);
        Assert.Empty(db.Context.Conversations);   // really invisible to this role

        var found = await ConversationWriter.FindOrAddAsync(db.Context, company.Id, CommunicationChannel.Telegram, "acct", "555", null, false, default);

        Assert.Equal(unlinked.Id, found.Id);
    }

    [Fact]
    public async Task CompanyLevelNotification_GoesOnlyToOwnerAndAdminGroups()
    {
        var hub = new RecordingHubContext();
        var notifier = new SignalRRealtimeNotifier(hub);
        var dto = new CommunicationDto("id", "co-1", null, null, "Telegram", "Inbound", "hi", null, "Received", DateTime.UtcNow, null);

        await notifier.NotifyCompanyLevelCommunicationAsync("co-1", dto);
        await notifier.NotifyNewCommunicationAsync("co-1", null, dto);           // normal unassigned contact: everyone

        Assert.Equal(new[] { "company:co-1:owners", "company:co-1:admins" }, hub.Sent[0].Groups);
        Assert.Equal(new[] { "company:co-1:all" }, hub.Sent[1].Groups);
    }

    // ================================================================ helpers

    private sealed class RaceOnce(string sql) : SaveChangesInterceptor
    {
        private bool fired;
        public int Fired => fired ? 1 : 0;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!fired)
            {
                // Only fire once the unit of work actually contains a message or conversation to store.
                var hasWork = eventData.Context!.ChangeTracker.Entries().Any(e => e.State == EntityState.Added
                    && (e.Entity is Communication || e.Entity is Conversation));
                if (hasWork)
                {
                    fired = true;
                    await eventData.Context.Database.ExecuteSqlRawAsync(sql, cancellationToken);
                }
            }

            return result;
        }
    }

    private sealed class RecordingHubContext : IHubContext<MessagingHub>
    {
        public List<(string[] Groups, string Method)> Sent { get; } = [];
        public IHubClients Clients => new RecordingClients(this);
        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class RecordingClients(RecordingHubContext owner) : IHubClients
        {
            public IClientProxy All => throw new NotSupportedException();
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
            public IClientProxy Client(string connectionId) => throw new NotSupportedException();
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
            public IClientProxy Group(string groupName) => new Proxy(owner, [groupName]);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy(owner, groupNames.ToArray());
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
            public IClientProxy User(string userId) => throw new NotSupportedException();
            public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
        }

        private sealed class Proxy(RecordingHubContext owner, string[] groups) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                owner.Sent.Add((groups, method));
                return Task.CompletedTask;
            }
        }
    }

    private static string Update(long messageId, long chatId, string text, long date = 1700000000) =>
        "{\"update_id\":" + messageId + ",\"message\":{\"message_id\":" + messageId + ",\"date\":" + date +
        ",\"chat\":{\"id\":" + chatId + ",\"type\":\"private\"},\"from\":{\"id\":9,\"is_bot\":false,\"first_name\":\"Ali\"},\"text\":" + JsonSerializer.Serialize(text) + "}}";

    private static TelegramService TelegramService(TestDb db, FakeRealtimeNotifier notifier, FakeTelegramApiClient? client = null) => new(
        db.Context, client ?? new FakeTelegramApiClient(), new FakeTokenCipher(), new ConfigurationBuilder().Build(), notifier,
        new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
        NullLogger<TelegramService>.Instance, new SqliteUniqueViolationDetector());

    private static (Company Company, TelegramAccount Bot, TelegramService Service, FakeRealtimeNotifier Notifier) Telegram(TestDb db)
    {
        var company = db.Add(new Company { Name = "Acme" });
        var bot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "first", EncryptedBotToken = new FakeTokenCipher().Encrypt("t"), CreatedAt = DateTime.UtcNow.AddDays(-1) });
        var notifier = new FakeRealtimeNotifier();
        return (company, bot, TelegramService(db, notifier), notifier);
    }

    private static (Company Company, WhatsAppAccount Account, WhatsAppService Service) WhatsApp(TestDb db)
    {
        var company = db.Add(new Company { Name = "Acme" });
        var account = db.Add(new WhatsAppAccount { CompanyId = company.Id, PhoneNumberId = "phone-number-id", WabaId = "w", EncryptedAccessToken = new FakeTokenCipher().Encrypt("t") });
        var notifications = new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
        var service = new WhatsAppService(db.Context, new FakeWhatsAppClient(), new FakeTokenCipher(), new FakeRealtimeNotifier(),
            new AuditLogService(db.Context), notifications, NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector());
        return (company, account, service);
    }

    private static IncomingWhatsAppMessage Wa(string id, string from, string text, DateTime? at = null) =>
        new(id, "phone-number-id", from, text, at ?? DateTime.UtcNow);

    private static InstagramService InstagramService(TestDb db) => new(
        db.Context, new FakeInstagramApiClient(), new FakeTokenCipher(), new FakeOAuthStateService(), new FakeRealtimeNotifier(),
        new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
        NullLogger<InstagramService>.Instance, new AuditLogService(db.Context), new SqliteUniqueViolationDetector());

    private static string InstagramPayload(string businessId, string senderId, params (string Mid, string Text, long Ts)[] messages)
    {
        var events = string.Join(",", messages.Select(m =>
            "{\"sender\":{\"id\":\"" + senderId + "\"},\"recipient\":{\"id\":\"" + businessId + "\"},\"timestamp\":" + m.Ts +
            ",\"message\":{\"mid\":\"" + m.Mid + "\",\"text\":" + JsonSerializer.Serialize(m.Text) + "}}"));
        return "{\"object\":\"instagram\",\"entry\":[{\"id\":\"" + businessId + "\",\"time\":1,\"messaging\":[" + events + "]}]}";
    }
}
