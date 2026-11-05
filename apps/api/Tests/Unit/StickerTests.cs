using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Stickers;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

public class StickerTests
{
    [Fact]
    public void EveryCatalogSticker_RendersAValidSmallWebp_Of512x512()
    {
        var artist = new StickerArtist();

        foreach (var sticker in StickerCatalog.Packs.SelectMany(p => p.Stickers))
        {
            var bytes = artist.RenderWebp(sticker);

            Assert.True(bytes.Length is > 100 and < 100 * 1024, $"{sticker.Id} is {bytes.Length} bytes");
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(bytes, 8, 4));
            // Optional eyeballing: BOS_STICKER_DUMP=<dir> writes PNG copies of every sticker.
            if (Environment.GetEnvironmentVariable("BOS_STICKER_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                using var preview = SixLabors.ImageSharp.Image.Load(bytes);
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(preview, Path.Combine(dump, sticker.Id + ".png"));
            }

            using var image = SixLabors.ImageSharp.Image.Load(bytes);
            Assert.Equal((512, 512), (image.Width, image.Height));
        }
    }

    [Fact]
    public async Task Seed_WritesMissingStickersOnce_AndPacksExposeSignedUrls()
    {
        var storage = new FakeFileStorageService();
        var service = new StickersService(storage, new StickerArtist());
        var total = StickerCatalog.Packs.Sum(p => p.Stickers.Count);

        var first = await service.SeedAsync();
        var second = await service.SeedAsync();

        Assert.Equal((total, 0), (first, second));
        Assert.All(StickerCatalog.Packs.SelectMany(p => p.Stickers), s => Assert.Contains(s.StorageKey, storage.Uploaded));
        var packs = service.GetPacks();
        Assert.Equal(["smileys", "business"], packs.Select(p => p.Id));
        Assert.All(packs.SelectMany(p => p.Stickers), s => Assert.StartsWith("https://fake-storage.test/download/stickers/", s.Url));
    }

    [Fact]
    public async Task SendSticker_GoesOutAsAStickerOnTelegramAndWhatsApp_ButInstagramRefuses()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var owner = db.Add(new User { CompanyId = company.Id, Name = "O", Email = "o@x.test", Role = Role.Owner });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "A", Phone = "+992900000001" });
        var bot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
        var wa = db.Add(new WhatsAppAccount { CompanyId = company.Id, PhoneNumberId = "pn", WabaId = "w", EncryptedAccessToken = "enc:t", IsActive = true });
        var ig = db.Add(new InstagramAccount { CompanyId = company.Id, InstagramBusinessAccountId = "ig", Username = "a", EncryptedAccessToken = "enc:t" });
        var tgConv = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "5" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, TelegramAccountId = bot.Id, ChatId = 5, TelegramUserId = 5, ConversationId = tgConv.Id });
        var waConv = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = wa.Id, ExternalThreadId = "992900000001" });
        db.Add(new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = waConv.Id, Channel = CommunicationChannel.Whatsapp, Direction = CommunicationDirection.Inbound, Content = "hi", ProviderMessageId = "w1" });
        var igConv = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Instagram, ChannelAccountId = ig.Id, ExternalThreadId = "igsid" });
        var storage = new FakeFileStorageService();
        await new StickersService(storage, new StickerArtist()).SeedAsync();
        var telegram = new FakeTelegramApiClient { UniqueIds = true };
        var whatsApp = new FakeWhatsAppClient { UniqueIds = true };
        var transcoder = new FakeAudioTranscoder();
        var gateway = new ChannelGateway(db.Context, telegram, whatsApp, new FakeInstagramApiClient(), new FakeGmailClient(), new FakeOutlookClient(), new FakeTokenCipher(), storage, transcoder);
        var actions = new MessageActionsService(db.Context, gateway, storage, new MessageAttachmentService(db.Context, storage, transcoder), new FakeRealtimeNotifier(), new AuditLogService(db.Context), NullLogger<MessageActionsService>.Instance);
        db.TenantContext.Set(company.Id, Role.Owner, null);
        var actor = new ChatActor(company.Id, owner.Id, Role.Owner);

        var sent = await actions.SendAsync(actor, tgConv.Id, new SendMessageRequest(StickerId: "heart"));
        await actions.SendAsync(actor, waConv.Id, new SendMessageRequest(StickerId: "business/star"));
        var refused = await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => actions.SendAsync(actor, igConv.Id, new SendMessageRequest(StickerId: "smile")));
        await Assert.ThrowsAsync<NotFoundException>(() => actions.SendAsync(actor, tgConv.Id, new SendMessageRequest(StickerId: "nope")));

        Assert.Equal(("Sticker", "image/webp"), (sent.Attachments.Single().Type, sent.Attachments.Single().MimeType));
        Assert.Equal(TelegramMediaKind.Sticker, Assert.Single(telegram.SentMedia).Kind);
        Assert.Equal("sticker", Assert.Single(whatsApp.SentMedia).Type);
        Assert.Equal("channel_feature_not_supported", refused.Code);
        Assert.Equal("[Sticker]", db.Context.Conversations.Single(c => c.Id == tgConv.Id).LastMessagePreview);
    }
}
