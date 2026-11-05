using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Migrations;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Runs the exact statements the BackfillConversations migration ships (SQLite dialect) over a database
// seeded like the legacy one: communications with no ConversationId.
public class ConversationBackfillTests
{
    private static void Backfill(TestDb db)
    {
        foreach (var statement in ConversationBackfillSql.Statements(BackfillDialect.Sqlite))
        {
            db.Context.Database.ExecuteSqlRaw(statement);
        }

        db.Context.ChangeTracker.Clear();
    }

    private static List<Conversation> All(TestDb db) => db.Context.Conversations.IgnoreQueryFilters().OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToList();

    [Fact]
    public void EmptyDatabase_IsANoOp()
    {
        using var db = TestDb.WithLegacyCommunications();
        Backfill(db);
        Assert.Empty(All(db));
    }

    [Fact]
    public void Telegram_OneConversationPerChatLink_MessagesAttached_LastMessageFilled()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var bot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "x" });
        var contact = Contact(db, company.Id);
        var link = db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = contact.Id, ChatId = 777, TelegramUserId = 1 });
        var first = Msg(db, company.Id, contact.Id, CommunicationChannel.Telegram, "hello", 1, "10");
        var last = Msg(db, company.Id, contact.Id, CommunicationChannel.Telegram, "  see you tomorrow  ", 2, "11", CommunicationDirection.Outbound);

        Backfill(db);

        var conversation = Assert.Single(All(db));
        Assert.Equal(CommunicationChannel.Telegram, conversation.Channel);
        Assert.Equal(bot.Id, conversation.ChannelAccountId);
        Assert.Equal("777", conversation.ExternalThreadId);
        Assert.Equal(contact.Id, conversation.ContactId);
        Assert.Equal(company.Id, conversation.CompanyId);
        Assert.Equal(last.Id, conversation.LastMessageId);
        Assert.Equal("see you tomorrow", conversation.LastMessagePreview);
        Assert.Equal(last.Timestamp, conversation.LastMessageAt);
        Assert.All(db.Context.Communications.IgnoreQueryFilters(), c => Assert.Equal(conversation.Id, c.ConversationId));
        Assert.Equal(conversation.Id, db.Context.TelegramChatLinks.IgnoreQueryFilters().Single(l => l.Id == link.Id).ConversationId);
        Assert.NotEqual(first.Id, conversation.LastMessageId);
    }

    [Fact]
    public void Instagram_LinkedAndUnlinkedLinks_BothGetConversations_UnlinkedKeepsPreview()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var account = db.Add(new InstagramAccount { CompanyId = company.Id, InstagramBusinessAccountId = "ig-1", Username = "shop", EncryptedAccessToken = "x" });
        var contact = Contact(db, company.Id);
        db.Add(new InstagramConversationLink { CompanyId = company.Id, ContactId = contact.Id, InstagramScopedId = "igsid-linked" });
        db.Add(new InstagramConversationLink { CompanyId = company.Id, ContactId = null, InstagramScopedId = "igsid-unlinked", LastMessagePreview = "Hi, price?" });
        var message = Msg(db, company.Id, contact.Id, CommunicationChannel.Instagram, "hello", 1, "m1");

        Backfill(db);

        var conversations = All(db);
        Assert.Equal(2, conversations.Count);
        var linked = conversations.Single(c => c.ExternalThreadId == "igsid-linked");
        var unlinked = conversations.Single(c => c.ExternalThreadId == "igsid-unlinked");
        Assert.All(conversations, c => Assert.Equal(account.Id, c.ChannelAccountId));
        Assert.Equal(contact.Id, linked.ContactId);
        Assert.Null(unlinked.ContactId);
        Assert.Equal("Hi, price?", unlinked.LastMessagePreview);
        Assert.Null(unlinked.LastMessageId);
        Assert.Equal(linked.Id, db.Context.Communications.IgnoreQueryFilters().Single(c => c.Id == message.Id).ConversationId);
        Assert.All(db.Context.InstagramConversationLinks.IgnoreQueryFilters(), l => Assert.NotNull(l.ConversationId));
    }

    [Fact]
    public void WhatsApp_PhoneVariantsCanonicalize_AndDuplicateContactsNeverCollide()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var account = db.Add(new WhatsAppAccount { CompanyId = company.Id, PhoneNumberId = "p", WabaId = "w", EncryptedAccessToken = "x" });
        var older = Contact(db, company.Id, phone: "+992 90 000 0001", createdDaysAgo: 5);
        var duplicate = Contact(db, company.Id, phone: "00992900000001", createdDaysAgo: 1);
        var local = Contact(db, company.Id, phone: "911111111");
        var noPhone = Contact(db, company.Id, phone: null);
        foreach (var c in new[] { older, duplicate, local, noPhone })
        {
            Msg(db, company.Id, c.Id, CommunicationChannel.Whatsapp, "hi", 1, "w-" + c.Id);
        }

        Backfill(db); // must not throw a unique violation on the shared canonical phone

        var threads = All(db).ToDictionary(c => c.ContactId!, c => c.ExternalThreadId);
        Assert.Equal("992900000001", threads[older.Id]);          // oldest contact keeps the real thread id
        Assert.Equal("legacy:" + duplicate.Id, threads[duplicate.Id]);
        Assert.Equal("992911111111", threads[local.Id]);
        Assert.Equal("legacy:" + noPhone.Id, threads[noPhone.Id]);
        Assert.All(All(db), c => Assert.Equal(account.Id, c.ChannelAccountId));
    }

    [Fact]
    public void EmailNotesCallsAndUnlinkedTelegramHistory_GetSensibleKeys()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var withEmail = Contact(db, company.Id, email: "Jamshed@Example.COM");
        var noLink = Contact(db, company.Id);
        Msg(db, company.Id, withEmail.Id, CommunicationChannel.Email, "mail", 1, "e1");
        Msg(db, company.Id, withEmail.Id, CommunicationChannel.ManualNote, "note", 2, null);
        Msg(db, company.Id, withEmail.Id, CommunicationChannel.PhoneCall, "call", 3, null);
        Msg(db, company.Id, noLink.Id, CommunicationChannel.Telegram, "orphan history", 4, "t1");

        Backfill(db);

        var byChannel = All(db).ToDictionary(c => (c.ContactId, c.Channel));
        var email = byChannel[(withEmail.Id, CommunicationChannel.Email)];
        Assert.Equal("jamshed@example.com", email.ExternalThreadId);
        Assert.Equal("legacy", email.ChannelAccountId);
        var note = byChannel[(withEmail.Id, CommunicationChannel.ManualNote)];
        Assert.Equal((withEmail.Id, "manual"), (note.ExternalThreadId, note.ChannelAccountId));
        Assert.Equal("manual", byChannel[(withEmail.Id, CommunicationChannel.PhoneCall)].ChannelAccountId);
        var orphan = byChannel[(noLink.Id, CommunicationChannel.Telegram)];
        Assert.Equal("legacy:" + noLink.Id, orphan.ExternalThreadId);
        Assert.Equal(4, All(db).Count);
        Assert.Empty(db.Context.Communications.IgnoreQueryFilters().Where(c => c.ConversationId == null));
    }

    [Fact]
    public void Idempotent_SecondAndThirdRunChangeNothing()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "x" });
        var contact = Contact(db, company.Id, phone: "+992900000001");
        db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = contact.Id, ChatId = 1, TelegramUserId = 1 });
        Msg(db, company.Id, contact.Id, CommunicationChannel.Telegram, "a", 1, "1");
        Msg(db, company.Id, contact.Id, CommunicationChannel.Whatsapp, "b", 2, "2");
        Msg(db, company.Id, contact.Id, CommunicationChannel.ManualNote, "c", 3, null);

        Backfill(db);
        var snapshot = Snapshot(db);
        Backfill(db);
        Backfill(db);

        Assert.Equal(3, snapshot.Conversations.Count);
        Assert.Equal(snapshot, Snapshot(db));
    }

    [Fact]
    public void NewMessagesAfterBackfill_AreLeftAlone_AndALaterRunOnlyPicksUpUnassignedOnes()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var contact = Contact(db, company.Id);
        Msg(db, company.Id, contact.Id, CommunicationChannel.ManualNote, "old", 1, null);
        Backfill(db);
        var conversation = Assert.Single(All(db));
        var existingLast = conversation.LastMessageId;

        // A message written by the new write path (already has a conversation) must not be touched
        // and must not change LastMessage* (those are maintained by the write path from now on).
        db.Context.Communications.Add(new Communication
        {
            CompanyId = company.Id, ContactId = contact.Id, ConversationId = conversation.Id, Channel = CommunicationChannel.ManualNote,
            Content = "new", Timestamp = DateTime.UtcNow.AddDays(1),
        });
        db.Context.SaveChanges();
        Backfill(db);

        Assert.Equal(existingLast, All(db).Single().LastMessageId);
        Assert.Single(All(db));
    }

    [Fact]
    public void MultiBot_UsesOldestActiveAccount_NotAnInactiveOlderOne()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "dead", EncryptedBotToken = "x", IsActive = false, CreatedAt = DateTime.UtcNow.AddDays(-30) });
        var oldestActive = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "old", EncryptedBotToken = "x", CreatedAt = DateTime.UtcNow.AddDays(-10) });
        db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "new", EncryptedBotToken = "x", CreatedAt = DateTime.UtcNow.AddDays(-1) });
        var contact = Contact(db, company.Id);
        db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = contact.Id, ChatId = 5, TelegramUserId = 1 });

        Backfill(db);

        Assert.Equal(oldestActive.Id, Assert.Single(All(db)).ChannelAccountId);
    }

    [Fact]
    public void TenantIsolation_SameChatIdInTwoCompanies_NeverCrossesCompanies()
    {
        using var db = TestDb.WithLegacyCommunications();
        var a = Company(db);
        var b = Company(db);
        var botA = db.Add(new TelegramAccount { CompanyId = a.Id, BotUsername = "a", EncryptedBotToken = "x" });
        var botB = db.Add(new TelegramAccount { CompanyId = b.Id, BotUsername = "b", EncryptedBotToken = "x" });
        var contactA = Contact(db, a.Id);
        var contactB = Contact(db, b.Id);
        db.Add(new TelegramChatLink { CompanyId = a.Id, ContactId = contactA.Id, ChatId = 100, TelegramUserId = 1 });
        db.Add(new TelegramChatLink { CompanyId = b.Id, ContactId = contactB.Id, ChatId = 100, TelegramUserId = 2 });
        Msg(db, a.Id, contactA.Id, CommunicationChannel.Telegram, "A secret", 1, "1");
        Msg(db, b.Id, contactB.Id, CommunicationChannel.Telegram, "B secret", 1, "1");

        Backfill(db);

        var conversations = All(db);
        Assert.Equal(2, conversations.Count);
        var convA = conversations.Single(c => c.CompanyId == a.Id);
        var convB = conversations.Single(c => c.CompanyId == b.Id);
        Assert.Equal(botA.Id, convA.ChannelAccountId);
        Assert.Equal(botB.Id, convB.ChannelAccountId);
        Assert.Equal("A secret", convA.LastMessagePreview);
        Assert.Equal("B secret", convB.LastMessagePreview);
        foreach (var message in db.Context.Communications.IgnoreQueryFilters())
        {
            var conversation = conversations.Single(c => c.Id == message.ConversationId);
            Assert.Equal(message.CompanyId, conversation.CompanyId);
            Assert.Equal(message.ContactId, conversation.ContactId);
        }
    }

    [Fact]
    public void MessagesWithoutAContact_AreLeftUnassigned_NotGuessed()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        db.Context.Communications.Add(new Communication { CompanyId = company.Id, ContactId = null, Channel = CommunicationChannel.Email, Content = "x" });
        db.Context.SaveChanges();

        Backfill(db);

        Assert.Empty(All(db));
        Assert.Equal(1, db.Context.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM communications WHERE \"conversationId\" IS NULL").Single());
    }

    [Fact]
    public void NoMessageContentIsEverChanged_AndNothingIsDeleted()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var contact = Contact(db, company.Id);
        Msg(db, company.Id, contact.Id, CommunicationChannel.ManualNote, "  keep   exactly  ", 1, null);
        var before = db.Context.Communications.IgnoreQueryFilters().AsNoTracking().Select(c => new { c.Content, c.Timestamp, c.Status, c.ProviderMessageId }).Single();

        Backfill(db);

        var after = db.Context.Communications.IgnoreQueryFilters().AsNoTracking().Select(c => new { c.Content, c.Timestamp, c.Status, c.ProviderMessageId }).Single();
        Assert.Equal(before.Content, after.Content);
        Assert.Equal(before.Timestamp, after.Timestamp);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.ProviderMessageId, after.ProviderMessageId);
        Assert.Equal(1, db.Context.Communications.IgnoreQueryFilters().Count());
    }

    [Fact]
    public void LongMessage_PreviewIsTruncatedLikeTheRuntime()
    {
        using var db = TestDb.WithLegacyCommunications();
        var company = Company(db);
        var contact = Contact(db, company.Id);
        Msg(db, company.Id, contact.Id, CommunicationChannel.ManualNote, new string('x', 200), 1, null);

        Backfill(db);

        Assert.Equal(new string('x', 120) + "…", Assert.Single(All(db)).LastMessagePreview);
    }

    // Everything the second run must NOT change, comparable by value.
    private static State Snapshot(TestDb db) => new(
        All(db).ToList().Select(c => (c.Id, c.CompanyId, c.ContactId, c.Channel, c.ChannelAccountId, c.ExternalThreadId, c.LastMessageId, c.LastMessageAt, c.LastMessagePreview)).ToList(),
        db.Context.Communications.IgnoreQueryFilters().AsNoTracking().OrderBy(c => c.Id).ToList().Select(c => (c.Id, c.ConversationId)).ToList(),
        db.Context.TelegramChatLinks.IgnoreQueryFilters().AsNoTracking().OrderBy(l => l.Id).ToList().Select(l => (l.Id, l.ConversationId)).ToList());

    private sealed record State(
        List<(string, string, string?, CommunicationChannel, string, string, string?, DateTime?, string?)> Conversations,
        List<(string, string?)> Messages,
        List<(string, string?)> Links)
    {
        public bool Equals(State? other) =>
            other is not null && Conversations.SequenceEqual(other.Conversations) && Messages.SequenceEqual(other.Messages) && Links.SequenceEqual(other.Links);

        public override int GetHashCode() => Conversations.Count;
    }

    private static Company Company(TestDb db) => db.Add(new Company { Name = "Co" + Guid.NewGuid().ToString("N")[..6] });

    private static Contact Contact(TestDb db, string companyId, string? phone = null, string? email = null, int createdDaysAgo = 0) =>
        db.Add(new Contact { CompanyId = companyId, FirstName = "C", Phone = phone, Email = email, CreatedAt = DateTime.UtcNow.AddDays(-createdDaysAgo) });

    private static Communication Msg(
        TestDb db, string companyId, string contactId, CommunicationChannel channel, string content, int minute, string? providerId,
        CommunicationDirection direction = CommunicationDirection.Inbound) =>
        db.Add(new Communication
        {
            CompanyId = companyId, ContactId = contactId, Channel = channel, Direction = direction, Content = content,
            ProviderMessageId = providerId, Timestamp = new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc),
        });
}

internal static class BackfillTestDbExtensions
{
    public static T Add<T>(this TestDb db, T entity) where T : class
    {
        db.Context.Add(entity);
        db.Context.SaveChanges();
        return entity;
    }
}
