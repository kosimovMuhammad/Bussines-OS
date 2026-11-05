using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// D4/D7: edits, deletes, reactions and button presses that come FROM the customer through the provider webhooks.
public class InboundMessageChangesTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public Contact Contact { get; }
        public FakeRealtimeNotifier Notifier { get; } = new();
        public FakeTelegramApiClient TelegramClient { get; } = new();
        public IChatEventPublisher Events { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Contact = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Ali" });
            Events = new ChatEventPublisher(Db.Context, new FakeFileStorageService(), Notifier, NullLogger<ChatEventPublisher>.Instance);
        }

        public NotificationService Notifications => new(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);

        public (Conversation Conversation, Communication Message) Thread(CommunicationChannel channel, string accountId, string thread, string providerId, string content = "hello")
        {
            var conversation = Db.Add(new Conversation { CompanyId = Company.Id, ContactId = Contact.Id, Channel = channel, ChannelAccountId = accountId, ExternalThreadId = thread });
            var message = new Communication
            {
                CompanyId = Company.Id, ContactId = Contact.Id, ConversationId = conversation.Id, Channel = channel, Direction = CommunicationDirection.Inbound,
                Content = content, ProviderMessageId = providerId, SenderExternalId = "cust",
            };
            Db.Context.Communications.Add(message);
            conversation.LastMessageId = message.Id;
            conversation.LastMessagePreview = content;
            Db.Context.SaveChanges();
            return (conversation, message);
        }

        public void Dispose() => Db.Dispose();
    }

    // ---------------------------------------------------------------- Telegram

    private static TelegramService Telegram(Fixture f) => new(
        f.Db.Context, f.TelegramClient, new FakeTokenCipher(), new ConfigurationBuilder().Build(), f.Notifier, f.Notifications,
        NullLogger<TelegramService>.Instance, new SqliteUniqueViolationDetector(), f.Events);

    [Fact]
    public async Task Telegram_EditedMessage_UpdatesTextKeepsHistory_AndPublishesMessageUpdated()
    {
        using var f = new Fixture();
        var bot = f.Db.Add(new TelegramAccount { CompanyId = f.Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var (conversation, message) = f.Thread(CommunicationChannel.Telegram, bot.Id, "555", "10", "helo");

        await Telegram(f).ProcessWebhookAsync(bot.WebhookSecret,
            """{"update_id":1,"edited_message":{"message_id":10,"date":1700000000,"edit_date":1700000100,"chat":{"id":555,"type":"private"},"from":{"id":555,"is_bot":false,"first_name":"Ali"},"text":"hello"}}""");

        f.Db.Context.ChangeTracker.Clear();
        var stored = f.Db.Context.Communications.Single();
        Assert.Equal(("hello", true), (stored.Content, stored.EditedAt is not null));
        Assert.Equal("helo", Assert.Single(f.Db.Context.CommunicationEdits).PreviousContent);
        Assert.Equal("hello", f.Db.Context.Conversations.Single().LastMessagePreview);
        var evt = Assert.Single(f.Notifier.Events);
        Assert.Equal(("MessageUpdated", conversation.Id), (evt.Name, evt.ConversationId));
        var dto = Assert.IsType<MessageDto>(evt.Payload);
        Assert.True(dto.IsEdited);
        Assert.Equal(message.Id, dto.Id);
    }

    [Fact]
    public async Task Telegram_EditOfUnknownMessage_IsIgnored()
    {
        using var f = new Fixture();
        var bot = f.Db.Add(new TelegramAccount { CompanyId = f.Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        f.Thread(CommunicationChannel.Telegram, bot.Id, "555", "10");

        await Telegram(f).ProcessWebhookAsync(bot.WebhookSecret,
            """{"update_id":1,"edited_message":{"message_id":999,"date":1,"chat":{"id":555,"type":"private"},"text":"x"}}""");

        Assert.Empty(f.Db.Context.CommunicationEdits);
        Assert.Empty(f.Notifier.Events);
    }

    [Fact]
    public async Task Telegram_Reaction_ReplacesTheCustomersPreviousOnes_AndEmptyListRemovesThem()
    {
        using var f = new Fixture();
        var bot = f.Db.Add(new TelegramAccount { CompanyId = f.Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        f.Thread(CommunicationChannel.Telegram, bot.Id, "555", "10");
        var service = Telegram(f);
        string Reaction(string newReaction) =>
            "{\"update_id\":1,\"message_reaction\":{\"chat\":{\"id\":555,\"type\":\"private\"},\"message_id\":10,\"user\":{\"id\":555,\"is_bot\":false,\"first_name\":\"Ali\"},\"date\":1,\"new_reaction\":" + newReaction + "}}";

        await service.ProcessWebhookAsync(bot.WebhookSecret, Reaction("[{\"type\":\"emoji\",\"emoji\":\"👍\"}]"));
        await service.ProcessWebhookAsync(bot.WebhookSecret, Reaction("[{\"type\":\"emoji\",\"emoji\":\"❤\"}]"));
        Assert.Equal(("❤", "555"), (Assert.Single(f.Db.Context.MessageReactions).Emoji, f.Db.Context.MessageReactions.Single().ExternalSenderId));

        await service.ProcessWebhookAsync(bot.WebhookSecret, Reaction("[]"));

        Assert.Empty(f.Db.Context.MessageReactions);
        Assert.Equal(3, f.Notifier.Events.Count(e => e.Name == "ReactionChanged"));
    }

    [Fact]
    public async Task Telegram_ButtonPress_IsAcknowledged_AndStoredAsInboundMessageWithTheButtonLabel()
    {
        using var f = new Fixture();
        var bot = f.Db.Add(new TelegramAccount { CompanyId = f.Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var (conversation, ours) = f.Thread(CommunicationChannel.Telegram, bot.Id, "555", "10", "Pick one");
        ours.ButtonsJson = """[[{"text":"Yes please","callbackData":"yes"},{"text":"No","callbackData":"no"}]]""";
        f.Db.Context.SaveChanges();
        var update = """{"update_id":1,"callback_query":{"id":"cb1","from":{"id":555,"is_bot":false,"first_name":"Ali"},"message":{"message_id":10,"date":1,"chat":{"id":555,"type":"private"}},"data":"yes"}}""";

        await Telegram(f).ProcessWebhookAsync(bot.WebhookSecret, update);
        await Telegram(f).ProcessWebhookAsync(bot.WebhookSecret, update);   // redelivery

        Assert.Equal(["answer:cb1", "answer:cb1"], f.TelegramClient.Calls);
        var pressed = f.Db.Context.Communications.Single(m => m.ProviderMessageId == "cb:cb1");
        Assert.Equal(("Yes please", CommunicationDirection.Inbound, ours.Id), (pressed.Content, pressed.Direction, pressed.ReplyToCommunicationId));
        Assert.Equal(pressed.Id, f.Db.Context.Conversations.Single(c => c.Id == conversation.Id).LastMessageId);
        Assert.Single(f.Notifier.Events, e => e.Name == "MessageCreated");
    }

    // ---------------------------------------------------------------- Instagram

    private static InstagramService Instagram(Fixture f) => new(
        f.Db.Context, new FakeInstagramApiClient(), new FakeTokenCipher(), new FakeOAuthStateService(), f.Notifier, f.Notifications,
        NullLogger<InstagramService>.Instance, new AuditLogService(f.Db.Context), new SqliteUniqueViolationDetector(), f.Events);

    private static string IgEvent(string inner) =>
        "{\"object\":\"instagram\",\"entry\":[{\"id\":\"ig-biz\",\"time\":1,\"messaging\":[{\"sender\":{\"id\":\"cust\"},\"recipient\":{\"id\":\"ig-biz\"},\"timestamp\":1700000000000," + inner + "}]}]}";

    [Fact]
    public async Task Instagram_Edit_Unsend_And_Reaction_AreAppliedToTheStoredMessage()
    {
        using var f = new Fixture();
        var account = f.Db.Add(new InstagramAccount { CompanyId = f.Company.Id, InstagramBusinessAccountId = "ig-biz", Username = "acme", EncryptedAccessToken = "x" });
        f.Thread(CommunicationChannel.Instagram, account.Id, "cust", "mid.1", "pric?");
        var service = Instagram(f);

        await service.ProcessWebhookAsync(IgEvent("\"message_edit\":{\"mid\":\"mid.1\",\"text\":\"price?\",\"num_edit\":1}"));
        Assert.Equal("price?", f.Db.Context.Communications.Single().Content);
        Assert.Equal("pric?", Assert.Single(f.Db.Context.CommunicationEdits).PreviousContent);

        await service.ProcessWebhookAsync(IgEvent("\"reaction\":{\"mid\":\"mid.1\",\"action\":\"react\",\"reaction\":\"love\",\"emoji\":\"❤️\"}"));
        Assert.Equal("❤️", Assert.Single(f.Db.Context.MessageReactions).Emoji);
        await service.ProcessWebhookAsync(IgEvent("\"reaction\":{\"mid\":\"mid.1\",\"action\":\"unreact\"}"));
        Assert.Empty(f.Db.Context.MessageReactions);

        await service.ProcessWebhookAsync(IgEvent("\"message\":{\"mid\":\"mid.1\",\"is_deleted\":true}"));
        f.Db.Context.ChangeTracker.Clear();
        var stored = f.Db.Context.Communications.Single();
        Assert.Equal((DeletedScope.Everyone, true), (stored.DeletedScope, stored.DeletedAt is not null));

        Assert.Equal(["MessageUpdated", "ReactionChanged", "ReactionChanged", "MessageDeleted"], f.Notifier.Events.Select(e => e.Name));
        Assert.Empty(f.Db.Context.Contacts.Where(c => c.Id != f.Contact.Id)); // no bogus contact from a non-message event
    }

    [Fact]
    public async Task Instagram_NewMessage_PublishesMessageCreated()
    {
        using var f = new Fixture();
        f.Db.Add(new InstagramAccount { CompanyId = f.Company.Id, InstagramBusinessAccountId = "ig-biz", Username = "acme", EncryptedAccessToken = "x" });

        await Instagram(f).ProcessWebhookAsync(IgEvent("\"message\":{\"mid\":\"mid.9\",\"text\":\"hi\"}"));

        // The message itself, the refreshed conversation-list row, and a hint that unread counters moved.
        Assert.Equal(["MessageCreated", "ConversationUpdated", "UnreadCountsChanged"], f.Notifier.Events.Select(e => e.Name));
        Assert.Equal("hi", Assert.IsType<MessageDto>(f.Notifier.Events[0].Payload).Content);
        var row = Assert.IsType<ConversationUpdateDto>(f.Notifier.Events[1].Payload);
        Assert.Equal(("hi", "Inbound"), (row.LastMessagePreview, row.LastMessageDirection));
    }

    // ---------------------------------------------------------------- WhatsApp

    [Fact]
    public async Task WhatsApp_Reaction_IsParsedAndStored_RemovalClearsIt()
    {
        using var f = new Fixture();
        var account = f.Db.Add(new WhatsAppAccount { CompanyId = f.Company.Id, PhoneNumberId = "pn-1", WabaId = "w", EncryptedAccessToken = "x" });
        f.Thread(CommunicationChannel.Whatsapp, account.Id, "992900000001", "wamid.1");
        var service = new WhatsAppService(f.Db.Context, new FakeWhatsAppClient(), new FakeTokenCipher(), f.Notifier, new AuditLogService(f.Db.Context),
            f.Notifications, NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector(), f.Events);
        string Payload(string emoji) =>
            "{\"entry\":[{\"changes\":[{\"value\":{\"metadata\":{\"phone_number_id\":\"pn-1\"},\"messages\":[{\"from\":\"992900000001\",\"id\":\"wamid.r\",\"type\":\"reaction\",\"reaction\":{\"message_id\":\"wamid.1\"" + emoji + "}}]}}]}]}";

        var reaction = Assert.Single(WhatsAppWebhookParser.ExtractIncomingReactions(Payload(",\"emoji\":\"👍\"")));
        Assert.Empty(WhatsAppWebhookParser.ExtractIncomingMessages(Payload(",\"emoji\":\"👍\""))); // not mistaken for a text message
        await service.ProcessIncomingReactionAsync(reaction);
        Assert.Equal(("👍", "992900000001"), (Assert.Single(f.Db.Context.MessageReactions).Emoji, f.Db.Context.MessageReactions.Single().ExternalSenderId));

        await service.ProcessIncomingReactionAsync(Assert.Single(WhatsAppWebhookParser.ExtractIncomingReactions(Payload(string.Empty))));

        Assert.Empty(f.Db.Context.MessageReactions);
        Assert.Equal(2, f.Notifier.Events.Count(e => e.Name == "ReactionChanged"));
    }

    [Fact]
    public async Task WhatsApp_NewMessage_UsesProfileName_ForTheAutoCreatedContact_AndPublishesMessageCreated()
    {
        using var f = new Fixture();
        f.Db.Add(new WhatsAppAccount { CompanyId = f.Company.Id, PhoneNumberId = "pn-1", WabaId = "w", EncryptedAccessToken = "x" });
        var service = new WhatsAppService(f.Db.Context, new FakeWhatsAppClient(), new FakeTokenCipher(), f.Notifier, new AuditLogService(f.Db.Context),
            f.Notifications, NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector(), f.Events);

        await service.ProcessIncomingMessageAsync(new IncomingWhatsAppMessage("wamid.9", "pn-1", "992900000007", "salom", DateTime.UtcNow, "Sheena Nelson"));

        var contact = f.Db.Context.Contacts.Single(c => c.Phone == "992900000007");
        Assert.Equal(("Sheena Nelson", NameSource.Auto), (contact.FirstName, contact.NameSource));
        Assert.Equal("Sheena Nelson", f.Db.Context.Conversations.Single().ExternalDisplayName);
        Assert.Contains(f.Notifier.Events, e => e.Name == "MessageCreated");
    }
}
