using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Part D: unified send, edit, delete, pin, forward, reactions, reports - against the real DataContext (SQLite)
// with fake provider clients, so the provider calls (and what is NOT called) are asserted too.
public class MessageActionsTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Sales { get; }
        public Contact Anna { get; }
        public FakeTelegramApiClient Telegram { get; } = new();
        public FakeWhatsAppClient WhatsApp { get; } = new() { UniqueIds = true };
        public FakeInstagramApiClient Instagram { get; } = new() { UniqueIds = true };
        public FakeRealtimeNotifier Notifier { get; } = new();
        public FakeFileStorageService Storage { get; private set; } = null!;
        public FakeAudioTranscoder Transcoder { get; private set; } = null!;
        public MessageActionsService Service { get; }
        public ConversationsService Reads { get; }
        public TelegramAccount Bot { get; }
        public ChatActor OwnerActor => new(Company.Id, Owner.Id, Role.Owner);
        public ChatActor SalesActor => new(Company.Id, Sales.Id, Role.Sales);

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "o@x.test", Role = Role.Owner });
            Sales = Db.Add(new User { CompanyId = Company.Id, Name = "Sam", Email = "s@x.test", Role = Role.Sales });
            Anna = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Anna", Email = "anna@x.test", Phone = "+992900000001" });
            Bot = Db.Add(new TelegramAccount { CompanyId = Company.Id, BotUsername = "acme_bot", EncryptedBotToken = "enc:bot-token" });
            Db.Add(new WhatsAppAccount { CompanyId = Company.Id, PhoneNumberId = "pn-1", WabaId = "waba", EncryptedAccessToken = "enc:wa-token", IsActive = true });
            Db.Add(new InstagramAccount { CompanyId = Company.Id, InstagramBusinessAccountId = "ig-biz", Username = "acme", EncryptedAccessToken = "enc:ig-token" });
            Storage = new FakeFileStorageService();
            Transcoder = new FakeAudioTranscoder();
            var gateway = new ChannelGateway(Db.Context, Telegram, WhatsApp, Instagram, new FakeGmailClient(), new FakeOutlookClient(), new FakeTokenCipher(), Storage, Transcoder);
            Service = new MessageActionsService(Db.Context, gateway, Storage, new MessageAttachmentService(Db.Context, Storage, Transcoder), Notifier, new AuditLogService(Db.Context), NullLogger<MessageActionsService>.Instance);
            Reads = new ConversationsService(Db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector());
            Db.TenantContext.Set(Company.Id, Role.Owner, null);
        }

        public Conversation Conv(CommunicationChannel channel, string thread, string? accountId = null, bool linked = true) =>
            Db.Add(new Conversation
            {
                CompanyId = Company.Id, Channel = channel, ExternalThreadId = thread, ContactId = linked ? Anna.Id : null,
                ChannelAccountId = accountId ?? channel switch
                {
                    CommunicationChannel.Telegram => Bot.Id,
                    CommunicationChannel.Whatsapp => Db.Context.WhatsAppAccounts.First().Id,
                    CommunicationChannel.Instagram => Db.Context.InstagramAccounts.First().Id,
                    _ => "x",
                },
            });

        public Communication Msg(Conversation c, string text, CommunicationDirection dir, string? providerId, User? sender = null, DateTime? at = null, CommunicationStatus? status = null)
        {
            var m = new Communication
            {
                CompanyId = Company.Id, ContactId = c.ContactId, ConversationId = c.Id, Channel = c.Channel, Direction = dir, Content = text,
                ProviderMessageId = providerId, SenderUserId = sender?.Id, Timestamp = at ?? DateTime.UtcNow,
                Status = status ?? (dir == CommunicationDirection.Inbound ? CommunicationStatus.Received : CommunicationStatus.Sent),
            };
            Db.Context.Communications.Add(m);
            c.LastMessageId = m.Id;
            c.LastMessageAt = m.Timestamp;
            c.LastMessagePreview = text;
            Db.Context.SaveChanges();
            return m;
        }

        public Communication Reload(Communication m) { Db.Context.ChangeTracker.Clear(); return Db.Context.Communications.Include(x => x.Reactions).Single(x => x.Id == m.Id); }
        public void Dispose() => Db.Dispose();
    }

    // ---------------------------------------------------------------- send

    [Fact]
    public async Task Send_Telegram_CallsTheBotWithReplyAndButtons_StoresSentMessage_AndPublishesEvents()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, TelegramAccountId = f.Bot.Id, ChatId = 555, TelegramUserId = 555, ConversationId = conv.Id, ContactId = f.Anna.Id });
        var inbound = f.Msg(conv, "question", CommunicationDirection.Inbound, "77");
        f.Telegram.NextMessageId = 900;

        var dto = await f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(
            Text: "answer", ReplyToMessageId: inbound.Id, Buttons: [[new MessageButtonDto("Open", "https://x.test", null), new MessageButtonDto("Yes", null, "yes")]]));

        Assert.Equal("send:555:answer:reply=77:buttons=2", Assert.Single(f.Telegram.Calls));
        Assert.Equal(("Sent", "Outbound", f.Owner.Id), (dto.Status, dto.Direction, dto.SenderUserId));
        Assert.Equal(inbound.Id, dto.ReplyTo!.Id);
        Assert.Equal(2, dto.Buttons![0].Count);
        var stored = f.Db.Context.Communications.Single(m => m.Id == dto.Id);
        Assert.Equal("900", stored.ProviderMessageId);
        Assert.Equal(dto.Id, f.Db.Context.Conversations.Single().LastMessageId);
        Assert.Contains(f.Notifier.Events, e => e.Name == "MessageCreated" && e.ConversationId == conv.Id && !e.CompanyLevel);
        Assert.Single(f.Notifier.Notified); // legacy newCommunication feed still fires
    }

    [Fact]
    public async Task Send_ProviderFailure_IsStoredAsFailed_AndTheClassifiedErrorIsThrown()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, TelegramAccountId = f.Bot.Id, ChatId = 555, TelegramUserId = 555, ConversationId = conv.Id });

        foreach (var (status, expected) in new (int, Type)[] { (401, typeof(ProviderUnauthorizedException)), (429, typeof(RateLimitedException)), (400, typeof(SendRejectedException)) })
        {
            f.Telegram.NextSendException = new ExternalServiceException("nope") { ProviderStatusCode = status };
            await Assert.ThrowsAsync(expected, () => f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "hi")));
        }

        f.Telegram.NextSendException = new ExternalServiceException("slow") { IsTimeout = true };
        await Assert.ThrowsAsync<ServiceUnavailableException>(() => f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "hi")));

        var failed = f.Db.Context.Communications.Where(m => m.Status == CommunicationStatus.Failed).ToList();
        Assert.Equal(4, failed.Count);
        Assert.Contains(failed, m => m.ErrorCode == "provider_unauthorized");
        Assert.Contains(failed, m => m.ErrorCode == "provider_unavailable");
    }

    [Fact]
    public async Task Send_WhatsApp_EnforcesThe24HourWindow_OnlyTemplatesOutsideIt()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Whatsapp, "992900000001");

        // never wrote -> window closed
        var closed = await Assert.ThrowsAsync<CodedAppException>(() => f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "hello")));
        Assert.Equal("whatsapp_window_expired", closed.Code);
        Assert.Empty(f.WhatsApp.SentTenantMessages);

        // approved template is allowed outside the window
        await f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(WhatsAppTemplate: new WhatsAppTemplateRef("hello_world", "en_US")));
        Assert.Equal(("992900000001", "hello_world", "en_US"), Assert.Single(f.WhatsApp.SentTenantTemplates));

        // customer writes -> window open -> free text and replies work
        var inbound = f.Msg(conv, "hi", CommunicationDirection.Inbound, "wamid.in", at: DateTime.UtcNow.AddHours(-1));
        await f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "hello"));
        await f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "re", ReplyToMessageId: inbound.Id));
        Assert.Equal("hello", Assert.Single(f.WhatsApp.SentTenantMessages).Message);
        Assert.Equal(("992900000001", "re", "wamid.in"), Assert.Single(f.WhatsApp.SentReplies));

        // 25 hours ago -> closed again
        f.Db.Context.Communications.Single(m => m.Id == inbound.Id).Timestamp = DateTime.UtcNow.AddHours(-25);
        f.Db.Context.SaveChanges();
        await Assert.ThrowsAsync<CodedAppException>(() => f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "late")));
    }

    [Fact]
    public async Task Send_RejectsUnsupportedFeatures_WithTheStable422Code()
    {
        using var f = new Fixture();
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");

        var buttons = await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() =>
            f.Service.SendAsync(f.OwnerActor, ig.Id, new SendMessageRequest(Text: "x", Buttons: [[new MessageButtonDto("a", null, "a")]])));

        Assert.Equal(("channel_feature_not_supported", 422), (buttons.Code, buttons.StatusCode));
        Assert.Empty(f.Instagram.Calls);
        await f.Service.SendAsync(f.OwnerActor, ig.Id, new SendMessageRequest(Text: "ok"));
        Assert.Single(f.Db.Context.Communications);
    }

    [Fact]
    public async Task Send_TemplateIsResolvedWithContactFields_AndBlockedConversationsRefuse()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var template = f.Db.Add(new Template { CompanyId = f.Company.Id, Name = "Greeting", Type = TemplateType.Contract, Content = "Hello {{firstName}}!" });

        var dto = await f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(TemplateId: template.Id));
        Assert.Equal("Hello Anna!", dto.Content);

        conv.IsBlocked = true;
        f.Db.Context.SaveChanges();
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "x")));
        Assert.Equal("conversation_blocked", ex.Code);
    }

    [Fact]
    public async Task Send_NoteConversation_StaysInsideTheCrm()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.ManualNote, f.Anna.Id, "manual");

        var dto = await f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "called, will follow up"));

        Assert.Equal("Sent", dto.Status);
        Assert.Empty(f.Telegram.Calls);
        Assert.Null(f.Db.Context.Communications.Single().ProviderMessageId);
    }

    // ---------------------------------------------------------------- edit

    [Fact]
    public async Task Edit_Telegram_WritesHistory_AndSyncsToTheCustomer()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, TelegramAccountId = f.Bot.Id, ChatId = 555, TelegramUserId = 555, ConversationId = conv.Id });
        var mine = f.Msg(conv, "typo", CommunicationDirection.Outbound, "42", f.Owner);

        var result = await f.Service.EditAsync(f.OwnerActor, mine.Id, "fixed");

        Assert.Equal("synced", result.ProviderSync.Status);
        Assert.Equal("edit:555:42:fixed:caption=False", Assert.Single(f.Telegram.Calls));
        Assert.True(result.Message.IsEdited);
        var edit = Assert.Single(f.Db.Context.CommunicationEdits);
        Assert.Equal(("typo", f.Owner.Id), (edit.PreviousContent, edit.EditedByUserId));
        Assert.Equal("fixed", f.Db.Context.Conversations.Single().LastMessagePreview);
        Assert.Contains(f.Notifier.Events, e => e.Name == "MessageUpdated");
    }

    [Fact]
    public async Task Edit_Instagram_AppliesLocally_AndSaysTheProviderCannot()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var mine = f.Msg(conv, "old", CommunicationDirection.Outbound, "mid.1", f.Owner);

        var result = await f.Service.EditAsync(f.OwnerActor, mine.Id, "new");

        Assert.Equal(("not_supported", "channel_feature_not_supported"), (result.ProviderSync.Status, result.ProviderSync.Code));
        Assert.Equal("new", f.Reload(mine).Content);
        Assert.Empty(f.Instagram.Calls);
    }

    [Fact]
    public async Task Edit_ProviderFailure_DoesNotLoseTheLocalEdit()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, TelegramAccountId = f.Bot.Id, ChatId = 555, TelegramUserId = 555, ConversationId = conv.Id });
        var mine = f.Msg(conv, "a", CommunicationDirection.Outbound, "42", f.Owner);
        f.Telegram.NextActionException = new ExternalServiceException("down") { IsTimeout = true };

        var result = await f.Service.EditAsync(f.OwnerActor, mine.Id, "b");

        Assert.Equal(("failed", "provider_unavailable"), (result.ProviderSync.Status, result.ProviderSync.Code));
        Assert.Equal("b", f.Reload(mine).Content);
    }

    [Fact]
    public async Task Edit_OnlyOwnOutboundMessages_SupervisorsMayEditAnyCrmMessage()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var owners = f.Msg(conv, "x", CommunicationDirection.Outbound, "m1", f.Owner);
        var customers = f.Msg(conv, "y", CommunicationDirection.Inbound, "m2");

        await Assert.ThrowsAsync<ForbiddenException>(() => f.Service.EditAsync(f.SalesActor, owners.Id, "hijack"));
        var notEditable = await Assert.ThrowsAsync<CodedAppException>(() => f.Service.EditAsync(f.OwnerActor, customers.Id, "rewrite history"));
        Assert.Equal("message_not_editable", notEditable.Code);
        var sales = f.Msg(conv, "s", CommunicationDirection.Outbound, "m3", f.Sales);
        await f.Service.EditAsync(f.OwnerActor, sales.Id, "supervisor fix");
        Assert.Equal("supervisor fix", f.Reload(sales).Content);
    }

    // ---------------------------------------------------------------- delete

    [Fact]
    public async Task DeleteLocal_HidesOnlyForThatUser_NothingGoesToTheProvider()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        var m = f.Msg(conv, "x", CommunicationDirection.Outbound, "42", f.Owner);

        await f.Service.DeleteAsync(f.OwnerActor, m.Id, "local");
        await f.Service.DeleteAsync(f.OwnerActor, m.Id, "local").ContinueWith(_ => { }); // second call: now invisible -> 404, no crash

        var mine = await f.Reads.ListMessagesAsync(f.Company.Id, f.Owner.Id, conv.Id, null, 10);
        var theirs = await f.Reads.ListMessagesAsync(f.Company.Id, f.Sales.Id, conv.Id, null, 10);
        Assert.Empty(mine.Items);
        Assert.Single(theirs.Items);
        Assert.Empty(f.Telegram.Calls);
        Assert.Null(f.Db.Context.Communications.Single().DeletedAt);
    }

    [Fact]
    public async Task DeleteEveryone_SoftDeletes_AndDeletesOnTelegram_Within48Hours()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, TelegramAccountId = f.Bot.Id, ChatId = 555, TelegramUserId = 555, ConversationId = conv.Id });
        var fresh = f.Msg(conv, "fresh", CommunicationDirection.Outbound, "42", f.Owner);
        var old = f.Msg(conv, "old", CommunicationDirection.Outbound, "41", f.Owner, at: DateTime.UtcNow.AddHours(-49));

        var ok = await f.Service.DeleteAsync(f.OwnerActor, fresh.Id, "everyone");
        var expired = await f.Service.DeleteAsync(f.OwnerActor, old.Id, "everyone");

        Assert.Equal("synced", ok.ProviderSync.Status);
        Assert.Equal("delete:555:42", Assert.Single(f.Telegram.Calls));
        Assert.True(ok.Message.IsDeleted);
        Assert.Equal("", ok.Message.Content);
        Assert.Equal(("failed", "telegram_delete_window_expired"), (expired.ProviderSync.Status, expired.ProviderSync.Code));
        Assert.True(f.Reload(old).DeletedAt is not null); // still deleted inside the CRM
        Assert.Equal(2, f.Notifier.Events.Count(e => e.Name == "MessageDeleted"));
    }

    [Fact]
    public async Task DeleteEveryone_Rules_EmailSmsRefused_StrangersMessagesNeedASupervisor()
    {
        using var f = new Fixture();
        var email = f.Conv(CommunicationChannel.Email, "anna@x.test");
        var em = f.Msg(email, "mail", CommunicationDirection.Outbound, "g1", f.Owner);
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var salesMsg = f.Msg(ig, "mine", CommunicationDirection.Outbound, "m1", f.Sales);
        var ownerMsg = f.Msg(ig, "boss", CommunicationDirection.Outbound, "m2", f.Owner);
        var inbound = f.Msg(ig, "cust", CommunicationDirection.Inbound, "m3");

        await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => f.Service.DeleteAsync(f.OwnerActor, em.Id, "everyone"));
        await Assert.ThrowsAsync<ForbiddenException>(() => f.Service.DeleteAsync(f.SalesActor, ownerMsg.Id, "everyone"));
        await Assert.ThrowsAsync<ForbiddenException>(() => f.Service.DeleteAsync(f.SalesActor, inbound.Id, "everyone"));
        var own = await f.Service.DeleteAsync(f.SalesActor, salesMsg.Id, "everyone");
        Assert.Equal("not_supported", own.ProviderSync.Status); // Instagram has no delete API: CRM-only
        await Assert.ThrowsAsync<BadRequestException>(() => f.Service.DeleteAsync(f.OwnerActor, ownerMsg.Id, "everybody"));
    }

    [Fact]
    public async Task BulkDelete_ReportsPerIdOutcomes_AndAppliesTheGoodOnes()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var a = f.Msg(conv, "a", CommunicationDirection.Outbound, "1", f.Owner);
        var b = f.Msg(conv, "b", CommunicationDirection.Outbound, "2", f.Owner);

        var result = await f.Service.BulkDeleteAsync(f.OwnerActor, [a.Id, "missing", b.Id], "everyone");

        Assert.Equal([true, false, true], result.Items.Select(i => i.Ok));
        Assert.Equal("not_found", result.Items[1].Code);
        Assert.Equal(2, f.Db.Context.Communications.Count(m => m.DeletedAt != null));
    }

    // ---------------------------------------------------------------- pin

    [Fact]
    public async Task Pin_IsCrmSide_ListedNewestFirst_AndDeletedMessagesAreUnpinned()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        var a = f.Msg(conv, "a", CommunicationDirection.Outbound, "1", f.Owner);
        var b = f.Msg(conv, "b", CommunicationDirection.Inbound, "2");

        await f.Service.PinAsync(f.OwnerActor, a.Id, true);
        await Task.Delay(5);
        var pinned = await f.Service.PinAsync(f.OwnerActor, b.Id, true);
        var list = await f.Service.ListPinnedAsync(f.OwnerActor, conv.Id);
        await f.Service.DeleteAsync(f.OwnerActor, a.Id, "everyone");
        var afterDelete = await f.Service.ListPinnedAsync(f.OwnerActor, conv.Id);
        await f.Service.PinAsync(f.OwnerActor, b.Id, false);

        Assert.True(pinned.Message.IsPinned);
        Assert.Equal([b.Id, a.Id], list.Select(m => m.Id));
        Assert.Equal([b.Id], afterDelete.Select(m => m.Id));
        Assert.Empty(await f.Service.ListPinnedAsync(f.OwnerActor, conv.Id));
        Assert.DoesNotContain(f.Telegram.Calls, c => c.StartsWith("pin"));
    }

    // ---------------------------------------------------------------- forward

    [Fact]
    public async Task Forward_BulkMessagesToSeveralConversations_KeepsOrder_AndReportsPerTargetFailures()
    {
        using var f = new Fixture();
        var source = f.Conv(CommunicationChannel.Telegram, "555");
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var wa = f.Conv(CommunicationChannel.Whatsapp, "992900000001");   // window closed -> this target fails
        var m1 = f.Msg(source, "first", CommunicationDirection.Inbound, "1", at: DateTime.UtcNow.AddMinutes(-2));
        var m2 = f.Msg(source, "second", CommunicationDirection.Outbound, "2", f.Owner, at: DateTime.UtcNow.AddMinutes(-1));

        var result = await f.Service.ForwardAsync(f.OwnerActor, [m2.Id, m1.Id], [ig.Id, wa.Id, "nope"]);

        Assert.Equal(["first", "second"], result.Messages.Select(m => m.Content));
        Assert.All(result.Messages, m => Assert.Equal(ig.Id, m.ConversationId));
        Assert.Equal([m1.Id, m2.Id], f.Db.Context.Communications.Where(m => m.ConversationId == ig.Id).OrderBy(m => m.Timestamp).Select(m => m.ForwardedFromCommunicationId));
        Assert.Equal(4, result.Failures.Count);
        Assert.Contains(result.Failures, x => x.ConversationId == wa.Id && x.Code == "whatsapp_window_expired");
        Assert.Contains(result.Failures, x => x.ConversationId == "nope" && x.Code == "conversation_not_found");
    }

    // ---------------------------------------------------------------- reactions

    [Fact]
    public async Task React_Telegram_ReplacesTheUsersPreviousReaction_AndSyncsTheNewestToTheProvider()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Telegram, "555");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, TelegramAccountId = f.Bot.Id, ChatId = 555, TelegramUserId = 555, ConversationId = conv.Id });
        var m = f.Msg(conv, "x", CommunicationDirection.Inbound, "9");

        await f.Service.ReactAsync(f.OwnerActor, m.Id, "👍");
        var second = await f.Service.ReactAsync(f.OwnerActor, m.Id, "❤");
        var removed = await f.Service.UnreactAsync(f.OwnerActor, m.Id, null);

        Assert.Equal(["react:555:9:👍", "react:555:9:❤", "react:555:9:"], f.Telegram.Calls);
        var reaction = Assert.Single(second.Message.Reactions);
        Assert.Equal(("❤", 1, true), (reaction.Emoji, reaction.Count, reaction.ReactedByMe));
        Assert.Empty(removed.Message.Reactions);
        Assert.Contains(f.Notifier.Events, e => e.Name == "ReactionChanged");
    }

    [Fact]
    public async Task React_WhatsApp_OnlyToInboundMessages_Instagram_Works_Email_IsRefused()
    {
        using var f = new Fixture();
        var wa = f.Conv(CommunicationChannel.Whatsapp, "992900000001");
        var waIn = f.Msg(wa, "in", CommunicationDirection.Inbound, "wamid.in");
        var waOut = f.Msg(wa, "out", CommunicationDirection.Outbound, "wamid.out", f.Owner);
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var igIn = f.Msg(ig, "in", CommunicationDirection.Inbound, "mid.1");
        var mail = f.Msg(f.Conv(CommunicationChannel.Email, "anna@x.test"), "mail", CommunicationDirection.Inbound, "g1");

        var ok = await f.Service.ReactAsync(f.OwnerActor, waIn.Id, "👍");
        var outbound = await f.Service.ReactAsync(f.OwnerActor, waOut.Id, "👍");
        var igOk = await f.Service.ReactAsync(f.OwnerActor, igIn.Id, "❤");

        Assert.Equal("synced", ok.ProviderSync.Status);
        Assert.Equal(("992900000001", "wamid.in", "👍"), Assert.Single(f.WhatsApp.SentReactions));
        Assert.Equal(("failed", "whatsapp_react_inbound_only"), (outbound.ProviderSync.Status, outbound.ProviderSync.Code));
        Assert.Equal("synced", igOk.ProviderSync.Status);
        Assert.Equal("react:igsid-1:mid.1:❤", Assert.Single(f.Instagram.Calls));
        await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => f.Service.ReactAsync(f.OwnerActor, mail.Id, "👍"));
    }

    // ---------------------------------------------------------------- reports / block

    [Fact]
    public async Task Report_StoresIt_CanBlockTheSender_AndOnlySupervisorsReview()
    {
        using var f = new Fixture();
        var conv = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var spam = f.Msg(conv, "buy now!!!", CommunicationDirection.Inbound, "m1");
        var mine = f.Msg(conv, "hello", CommunicationDirection.Outbound, "m2", f.Owner);

        var report = await f.Service.ReportAsync(f.SalesActor, spam.Id, new ReportMessageRequest("spam", BlockSender: true));
        var wrong = await Assert.ThrowsAsync<CodedAppException>(() => f.Service.ReportAsync(f.SalesActor, mine.Id, new ReportMessageRequest("x")));

        Assert.Equal("only_customer_messages_can_be_reported", wrong.Code);
        Assert.True(f.Db.Context.Conversations.Single().IsBlocked);
        await Assert.ThrowsAsync<CodedAppException>(() => f.Service.SendAsync(f.OwnerActor, conv.Id, new SendMessageRequest(Text: "hi")));
        await Assert.ThrowsAsync<ForbiddenException>(() => f.Service.ListReportsAsync(f.SalesActor, new QueryReportsRequest()));
        var listed = Assert.Single(await f.Service.ListReportsAsync(f.OwnerActor, new QueryReportsRequest(Resolved: false)));
        Assert.Equal((report.Id, "spam", "Sam", "buy now!!!"), (listed.Id, listed.Reason, listed.ReporterName, listed.MessagePreview));

        await f.Service.ResolveReportAsync(f.OwnerActor, report.Id);
        Assert.Empty(await f.Service.ListReportsAsync(f.OwnerActor, new QueryReportsRequest(Resolved: false)));
        Assert.Single(await f.Service.ListReportsAsync(f.OwnerActor, new QueryReportsRequest(Resolved: true)));

        // Unblocking is a supervisor decision.
        await Assert.ThrowsAsync<ForbiddenException>(() => f.Reads.UpdateAsync(f.Company.Id, f.Sales.Id, conv.Id, new UpdateConversationRequest(IsBlocked: false), Role.Sales));
        var unblocked = await f.Reads.UpdateAsync(f.Company.Id, f.Owner.Id, conv.Id, new UpdateConversationRequest(IsBlocked: false), Role.Owner);
        Assert.False(unblocked.IsBlocked);
    }

    // ---------------------------------------------------------------- visibility / capabilities

    [Fact]
    public async Task Actions_OnInvisibleOrForeignMessages_Are404()
    {
        using var f = new Fixture();
        var unlinked = f.Conv(CommunicationChannel.Telegram, "999", linked: false);
        var m = f.Msg(unlinked, "who", CommunicationDirection.Inbound, "1");
        var other = f.Db.Add(new Company { Name = "Other" });
        var salesInOther = new ChatActor(other.Id, f.Sales.Id, Role.Owner);

        f.Db.TenantContext.Set(f.Company.Id, Role.Sales, null);   // unlinked chats are Owner/Admin only
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.ReactAsync(f.SalesActor, m.Id, "👍"));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.SendAsync(f.SalesActor, unlinked.Id, new SendMessageRequest(Text: "x")));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Service.PinAsync(salesInOther, m.Id, true));
    }

    [Fact]
    public void Capabilities_MatchTheDocumentedProviderApis()
    {
        var telegram = ChannelCapabilities.For(CommunicationChannel.Telegram);
        var whatsApp = ChannelCapabilities.For(CommunicationChannel.Whatsapp);
        var instagram = ChannelCapabilities.For(CommunicationChannel.Instagram);
        var email = ChannelCapabilities.For(CommunicationChannel.Email);

        Assert.True(telegram.CanEditForCustomer && telegram.CanDeleteForCustomer && telegram.CanSendVoice && telegram.CanSendSticker);
        Assert.False(whatsApp.CanEditForCustomer || whatsApp.CanDeleteForCustomer);
        Assert.True(whatsApp.CanReact && whatsApp.HasMessagingWindow && whatsApp.CanSendVoice && whatsApp.CanSendSticker);
        // voice goes out as an M4A "audio" attachment; the Instagram API has no edit and no unsend
        Assert.True(instagram.CanReact && instagram.HasMessagingWindow && instagram.CanSendVoice);
        Assert.False(instagram.CanSendSticker || instagram.CanEditForCustomer || instagram.CanDeleteForCustomer);
        Assert.False(email.CanReact || email.CanDeleteForCustomer || email.HasMessagingWindow);
        Assert.All(new[] { telegram, whatsApp, instagram, email }, c => Assert.True(c.CanEditLocal && c.CanDeleteLocal));
    }
}
