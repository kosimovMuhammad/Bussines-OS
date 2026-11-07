using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Conversations created by the backfill with a 'legacy:{contactId}' thread: re-attached to their chat link when one
// exists, otherwise read-only with a coded 422 instead of an exception.
public class LegacyConversationTests
{
    private static (MessageActionsService Actions, FakeTelegramApiClient Telegram, ChatActor Actor) Build(TestDb db, string companyId, string userId)
    {
        var storage = new FakeFileStorageService();
        var telegram = new FakeTelegramApiClient { UniqueIds = true };
        var transcoder = new FakeAudioTranscoder();
        var gateway = new ChannelGateway(db.Context, telegram, new FakeWhatsAppClient(), new FakeInstagramApiClient(), new FakeGmailClient(), new FakeOutlookClient(), new FakeTokenCipher(), storage, transcoder);
        var actions = new MessageActionsService(db.Context, gateway, storage, new MessageAttachmentService(db.Context, storage, transcoder), new FakeRealtimeNotifier(), new AuditLogService(db.Context), NullLogger<MessageActionsService>.Instance);
        db.TenantContext.Set(companyId, Role.Owner, null);
        return (actions, telegram, new ChatActor(companyId, userId, Role.Owner));
    }

    [Fact]
    public async Task LegacyDuplicateThread_SendsThroughTheContactsChatLink()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var owner = db.Add(new User { CompanyId = company.Id, Name = "O", Email = "o@x.test", Role = Role.Owner });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "A" });
        var bot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var real = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "8095" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = contact.Id, TelegramAccountId = bot.Id, ChatId = 8095, TelegramUserId = 8095, ConversationId = real.Id });
        var legacy = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "legacy:" + contact.Id });
        var (actions, telegram, actor) = Build(db, company.Id, owner.Id);

        await actions.SendAsync(actor, legacy.Id, new SendMessageRequest(Text: "hello"));

        Assert.Equal("send:8095:hello:reply=:buttons=0", Assert.Single(telegram.Calls));
        var reasons = await ConversationSendability.ReadOnlyReasonsAsync(db.Context, company.Id, [legacy], default);
        Assert.Empty(reasons);
    }

    [Fact]
    public async Task LegacyThreadWithoutAnyChat_IsReadOnly_AndSendIsACoded422WithoutAFailedMessage()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var owner = db.Add(new User { CompanyId = company.Id, Name = "O", Email = "o@x.test", Role = Role.Owner });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "A" });
        var bot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var legacy = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "legacy:" + contact.Id });
        var (actions, telegram, actor) = Build(db, company.Id, owner.Id);

        var error = await Assert.ThrowsAsync<CodedAppException>(() => actions.SendAsync(actor, legacy.Id, new SendMessageRequest(Text: "hello")));

        Assert.Equal(("conversation_read_only", 422), (error.Code, error.StatusCode));
        Assert.Empty(telegram.Calls);
        Assert.Empty(db.Context.Communications);
        var reasons = await ConversationSendability.ReadOnlyReasonsAsync(db.Context, company.Id, [legacy], default);
        Assert.Equal(ConversationSendability.NoTelegramChat, reasons[legacy.Id]);
    }

    [Fact]
    public async Task LegacyWhatsAppThreadWithoutPhone_IsReadOnly()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var noPhone = db.Add(new Contact { CompanyId = company.Id, FirstName = "A" });
        var withPhone = db.Add(new Contact { CompanyId = company.Id, FirstName = "B", Phone = "+992900000001" });
        var a = db.Add(new Conversation { CompanyId = company.Id, ContactId = noPhone.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = "legacy", ExternalThreadId = "legacy:" + noPhone.Id, Contact = noPhone });
        var b = db.Add(new Conversation { CompanyId = company.Id, ContactId = withPhone.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = "legacy", ExternalThreadId = "legacy:" + withPhone.Id, Contact = withPhone });

        var reasons = await ConversationSendability.ReadOnlyReasonsAsync(db.Context, company.Id, [a, b], default);

        Assert.Equal([(a.Id, ConversationSendability.NoPhoneNumber)], reasons.Select(r => (r.Key, r.Value)));
    }

    [Fact]
    public async Task Repair_AttachesAnUnownedChatLink_LeavesOwnedOnesAndCountsReadOnly_AndIsIdempotent()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var bot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var free = db.Add(new Contact { CompanyId = company.Id, FirstName = "Free" });
        var owned = db.Add(new Contact { CompanyId = company.Id, FirstName = "Owned" });
        var none = db.Add(new Contact { CompanyId = company.Id, FirstName = "None" });
        var freeConv = db.Add(new Conversation { CompanyId = company.Id, ContactId = free.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "legacy:" + free.Id });
        var freeLink = db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = free.Id, TelegramAccountId = bot.Id, ChatId = 111, TelegramUserId = 111 });
        var realOwned = db.Add(new Conversation { CompanyId = company.Id, ContactId = owned.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "222" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, ContactId = owned.Id, TelegramAccountId = bot.Id, ChatId = 222, TelegramUserId = 222, ConversationId = realOwned.Id });
        var ownedLegacy = db.Add(new Conversation { CompanyId = company.Id, ContactId = owned.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "legacy:" + owned.Id });
        db.Add(new Conversation { CompanyId = company.Id, ContactId = none.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "legacy:" + none.Id });
        var repair = new ConversationLinkRepair(db.Context);

        var first = await repair.RunAsync();
        var second = await repair.RunAsync();

        Assert.Equal(new ConversationLinkRepairResult(1, 1, 1), first);
        Assert.Equal(new ConversationLinkRepairResult(0, 1, 1), second);
        Assert.Equal((freeConv.Id, "111"), (freeLink.ConversationId, freeConv.ExternalThreadId));
        Assert.Equal("legacy:" + owned.Id, ownedLegacy.ExternalThreadId);
    }
}
