using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// E3: files customers send (Telegram, WhatsApp, Instagram) are copied into our storage and shown as attachments.
public class InboundMediaTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public FakeFileStorageService Storage { get; } = new();
        public FakeRealtimeNotifier Notifier { get; } = new();
        public InboundMediaStore Media { get; }
        public IChatEventPublisher Events { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Media = new InboundMediaStore(Storage, NullLogger<InboundMediaStore>.Instance);
            Events = new ChatEventPublisher(Db.Context, Storage, Notifier, NullLogger<ChatEventPublisher>.Instance);
        }

        public NotificationService Notifications => new(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);

        public List<MessageAttachment> Attachments => Db.Context.MessageAttachments.OrderBy(a => a.CreatedAt).ToList();

        public void Dispose() => Db.Dispose();
    }

    // ---------------------------------------------------------------- Telegram

    [Fact]
    public async Task Telegram_Photo_Voice_Document_Sticker_AreDownloadedIntoOurStorage()
    {
        using var f = new Fixture();
        var bot = f.Db.Add(new TelegramAccount { CompanyId = f.Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var client = new FakeTelegramApiClient { NextDownload = new TelegramDownloadedFile([1, 2, 3, 4], "image/jpeg", "file.jpg") };
        var service = new TelegramService(f.Db.Context, client, new FakeTokenCipher(), new ConfigurationBuilder().Build(), f.Notifier, f.Notifications,
            NullLogger<TelegramService>.Instance, new SqliteUniqueViolationDetector(), f.Events, f.Media);
        string Update(int id, string body) =>
            "{\"update_id\":" + id + ",\"message\":{\"message_id\":" + id + ",\"date\":1700000000,\"chat\":{\"id\":555,\"type\":\"private\"},\"from\":{\"id\":555,\"is_bot\":false,\"first_name\":\"Ali\"}," + body + "}}";

        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(1, "\"caption\":\"my cat\",\"photo\":[{\"file_id\":\"small\",\"width\":90,\"height\":60},{\"file_id\":\"big\",\"width\":1280,\"height\":853,\"file_size\":4}]"));
        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(2, "\"voice\":{\"file_id\":\"v1\",\"duration\":12,\"mime_type\":\"audio/ogg\",\"file_size\":9}"));
        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(3, "\"document\":{\"file_id\":\"d1\",\"file_name\":\"offer.pdf\",\"mime_type\":\"application/pdf\"}"));
        await service.ProcessWebhookAsync(bot.WebhookSecret, Update(4, "\"sticker\":{\"file_id\":\"s1\",\"width\":512,\"height\":512,\"is_animated\":true}"));

        var rows = f.Attachments;
        Assert.Equal([MessageAttachmentType.Image, MessageAttachmentType.Voice, MessageAttachmentType.File, MessageAttachmentType.Sticker], rows.Select(a => a.Type));
        Assert.All(rows, a => Assert.NotEmpty(a.StorageKey));
        Assert.Equal(4, f.Storage.Uploaded.Count);
        Assert.Equal(("big", 1280, 853), (rows[0].ProviderFileId, rows[0].Width, rows[0].Height));
        Assert.Equal(12, rows[1].DurationSec);
        Assert.Equal(("offer.pdf", "application/pdf"), (rows[2].FileName, rows[2].MimeType));
        Assert.Equal("application/x-tgsticker", rows[3].MimeType);

        var photoMessage = f.Db.Context.Communications.Include(c => c.Attachments).Single(c => c.ProviderMessageId == "1");
        Assert.Equal("my cat", photoMessage.Content);
        var conversation = f.Db.Context.Conversations.Single();
        Assert.Equal("[Sticker]", conversation.LastMessagePreview);
        Assert.Equal(4, f.Notifier.Events.Count(e => e.Name == "MessageCreated"));
        var created = f.Notifier.Events.Select(e => e.Payload).OfType<MessageDto>().First();
        Assert.StartsWith("https://fake-storage.test/download/", Assert.Single(created.Attachments).Url);
    }

    [Fact]
    public async Task Telegram_FileTooBigToDownload_KeepsAPlaceholderWithTheFileId()
    {
        using var f = new Fixture();
        var bot = f.Db.Add(new TelegramAccount { CompanyId = f.Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var client = new FakeTelegramApiClient { NextDownload = null };
        var service = new TelegramService(f.Db.Context, client, new FakeTokenCipher(), new ConfigurationBuilder().Build(), f.Notifier, f.Notifications,
            NullLogger<TelegramService>.Instance, new SqliteUniqueViolationDetector(), f.Events, f.Media);

        await service.ProcessWebhookAsync(bot.WebhookSecret,
            "{\"update_id\":1,\"message\":{\"message_id\":1,\"date\":1,\"chat\":{\"id\":555,\"type\":\"private\"},\"from\":{\"id\":555,\"is_bot\":false,\"first_name\":\"Ali\"},\"video\":{\"file_id\":\"huge\",\"file_size\":99000000,\"duration\":60}}}");

        var attachment = Assert.Single(f.Attachments);
        Assert.Equal(("huge", "", MessageAttachmentType.Video), (attachment.ProviderFileId, attachment.StorageKey, attachment.Type));
        Assert.Empty(f.Storage.Uploaded);
        var dto = Assert.IsType<MessageDto>(f.Notifier.Events.Single(e => e.Name == "MessageCreated").Payload);
        Assert.Null(Assert.Single(dto.Attachments).Url);
    }

    // ---------------------------------------------------------------- WhatsApp

    [Fact]
    public async Task WhatsApp_ImageWithCaption_AndVoiceNote_AreDownloadedWithTheAccountToken()
    {
        using var f = new Fixture();
        f.Db.Add(new WhatsAppAccount { CompanyId = f.Company.Id, PhoneNumberId = "pn-1", WabaId = "w", EncryptedAccessToken = "enc:t" });
        var client = new FakeWhatsAppClient { NextDownload = ([9, 9, 9], "image/jpeg") };
        var service = new WhatsAppService(f.Db.Context, client, new FakeTokenCipher(), f.Notifier, new AuditLogService(f.Db.Context), f.Notifications,
            NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector(), f.Events, f.Media);
        const string json = """
            {"entry":[{"changes":[{"value":{"metadata":{"phone_number_id":"pn-1"},"contacts":[{"profile":{"name":"Sheena"},"wa_id":"992900000001"}],
              "messages":[
                {"from":"992900000001","id":"wamid.1","timestamp":"1700000000","type":"image","image":{"id":"media-1","mime_type":"image/jpeg","caption":"the menu"}},
                {"from":"992900000001","id":"wamid.2","timestamp":"1700000001","type":"audio","audio":{"id":"media-2","mime_type":"audio/ogg; codecs=opus","voice":true}}]}}]}]}
            """;

        foreach (var message in WhatsAppWebhookParser.ExtractIncomingMessages(json))
        {
            await service.ProcessIncomingMessageAsync(message);
        }

        var rows = f.Attachments;
        Assert.Equal([MessageAttachmentType.Image, MessageAttachmentType.Voice], rows.Select(a => a.Type));
        Assert.Equal(["media-1", "media-2"], rows.Select(a => a.ProviderFileId));
        Assert.Equal("the menu", f.Db.Context.Communications.Single(c => c.ProviderMessageId == "wamid.1").Content);
        Assert.Equal("[Voice message]", f.Db.Context.Conversations.Single().LastMessagePreview);
    }

    // ---------------------------------------------------------------- Instagram

    [Fact]
    public async Task Instagram_ImageIsCopied_SharedPostBecomesALinkCard_AttachmentOnlyMessagesAreKept()
    {
        using var f = new Fixture();
        f.Db.Add(new InstagramAccount { CompanyId = f.Company.Id, InstagramBusinessAccountId = "ig-biz", Username = "acme", EncryptedAccessToken = "x" });
        var downloader = new FakeRemoteImageDownloader { Next = ([7, 7], "image/jpeg") };
        var service = new InstagramService(f.Db.Context, new FakeInstagramApiClient(), new FakeTokenCipher(), new FakeOAuthStateService(), f.Notifier, f.Notifications,
            NullLogger<InstagramService>.Instance, new AuditLogService(f.Db.Context), new SqliteUniqueViolationDetector(), f.Events, f.Media, downloader);
        string Event(string mid, string attachments) =>
            "{\"object\":\"instagram\",\"entry\":[{\"id\":\"ig-biz\",\"time\":1,\"messaging\":[{\"sender\":{\"id\":\"cust\"},\"recipient\":{\"id\":\"ig-biz\"},\"timestamp\":1700000000000,\"message\":{\"mid\":\"" + mid + "\",\"attachments\":" + attachments + "}}]}]}";

        await service.ProcessWebhookAsync(Event("mid.1", "[{\"type\":\"image\",\"payload\":{\"url\":\"https://cdn.test/a.jpg\"}}]"));
        await service.ProcessWebhookAsync(Event("mid.2", "[{\"type\":\"share\",\"payload\":{\"url\":\"https://instagram.com/p/abc\",\"title\":\"Nice post\"}}]"));

        var rows = f.Attachments;
        Assert.Equal([MessageAttachmentType.Image, MessageAttachmentType.Link], rows.Select(a => a.Type));
        Assert.Equal(["https://cdn.test/a.jpg"], downloader.Urls);
        Assert.NotEmpty(rows[0].StorageKey);
        Assert.Equal(("https://instagram.com/p/abc", "Nice post", ""), (rows[1].LinkUrl, rows[1].LinkTitle, rows[1].StorageKey));
        Assert.Equal(2, f.Db.Context.Communications.Count());
        var link = f.Notifier.Events.Select(e => e.Payload).OfType<MessageDto>().Last().Attachments.Single();
        Assert.Equal(("Link", "Nice post", "https://instagram.com/p/abc"), (link.Type, link.FileName, link.Url));
    }
}
