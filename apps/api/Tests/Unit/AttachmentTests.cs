using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Files;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Part E: preparing files (presign/confirm), sending media on every channel, voice transcoding, forwarding media.
public class AttachmentTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public Contact Anna { get; }
        public FakeTelegramApiClient Telegram { get; } = new() { UniqueIds = true };
        public FakeWhatsAppClient WhatsApp { get; } = new() { UniqueIds = true };
        public FakeInstagramApiClient Instagram { get; } = new() { UniqueIds = true };
        public FakeFileStorageService Storage { get; } = new();
        public FakeAudioTranscoder Transcoder { get; } = new();
        public MessageAttachmentService Attachments { get; }
        public MessageActionsService Actions { get; }
        public ChatActor Actor => new(Company.Id, Owner.Id, Role.Owner);

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "o@x.test", Role = Role.Owner });
            Anna = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Anna", Phone = "+992900000001" });
            Db.Add(new TelegramAccount { CompanyId = Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
            Db.Add(new WhatsAppAccount { CompanyId = Company.Id, PhoneNumberId = "pn-1", WabaId = "w", EncryptedAccessToken = "enc:t", IsActive = true });
            Db.Add(new InstagramAccount { CompanyId = Company.Id, InstagramBusinessAccountId = "ig-biz", Username = "a", EncryptedAccessToken = "enc:t" });
            Attachments = new MessageAttachmentService(Db.Context, Storage, Transcoder);
            var gateway = new ChannelGateway(Db.Context, Telegram, WhatsApp, Instagram, new FakeGmailClient(), new FakeOutlookClient(), new FakeTokenCipher(), Storage, Transcoder);
            Actions = new MessageActionsService(Db.Context, gateway, Storage, Attachments, new FakeRealtimeNotifier(), new AuditLogService(Db.Context), NullLogger<MessageActionsService>.Instance);
            Db.TenantContext.Set(Company.Id, Role.Owner, null);
        }

        public Conversation Conv(CommunicationChannel channel, string thread)
        {
            var conversation = Db.Add(new Conversation
            {
                CompanyId = Company.Id, ContactId = Anna.Id, Channel = channel, ExternalThreadId = thread,
                ChannelAccountId = channel switch
                {
                    CommunicationChannel.Telegram => Db.Context.TelegramAccounts.First().Id,
                    CommunicationChannel.Whatsapp => Db.Context.WhatsAppAccounts.First().Id,
                    _ => Db.Context.InstagramAccounts.First().Id,
                },
            });
            if (channel == CommunicationChannel.Telegram)
            {
                Db.Add(new TelegramChatLink { CompanyId = Company.Id, TelegramAccountId = conversation.ChannelAccountId, ChatId = long.Parse(thread), TelegramUserId = 1, ConversationId = conversation.Id });
            }

            if (channel == CommunicationChannel.Whatsapp)
            {
                Db.Add(new Communication { CompanyId = Company.Id, ContactId = Anna.Id, ConversationId = conversation.Id, Channel = channel, Direction = CommunicationDirection.Inbound, Content = "hi", ProviderMessageId = "wamid.in", Timestamp = DateTime.UtcNow });
            }

            return conversation;
        }

        // Simulates presign -> PUT -> confirm for an uploaded file.
        public async Task<PendingAttachmentDto> UploadAsync(Conversation conversation, string fileName, string mime, int bytes = 100, string? kind = null, int? duration = null)
        {
            var presigned = await Attachments.PresignAsync(Company.Id, Owner.Id, new PresignUploadRequest(fileName, mime, null, null, null, FilePurposes.MessageAttachment, conversation.Id, bytes, kind));
            await Storage.UploadAsync(presigned.S3Key, new byte[bytes], mime);
            return await Attachments.ConfirmAsync(Company.Id, Owner.Id,
                new ConfirmFileRequest(presigned.S3Key, fileName, mime, bytes, null, null, null, FilePurposes.MessageAttachment, conversation.Id, kind, duration));
        }

        public void Dispose() => Db.Dispose();
    }

    // ---------------------------------------------------------------- presign / confirm

    [Fact]
    public async Task Presign_ChecksTheChannelsLimitsBeforeUploading_AndConfirmChecksTheRealSize()
    {
        using var f = new Fixture();
        var wa = f.Conv(CommunicationChannel.Whatsapp, "992900000001");
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");

        var tooBig = await Assert.ThrowsAsync<CodedAppException>(() => f.Attachments.PresignAsync(f.Company.Id, f.Owner.Id,
            new PresignUploadRequest("big.jpg", "image/jpeg", null, null, null, FilePurposes.MessageAttachment, wa.Id, 6 * 1024 * 1024)));
        var wrongType = await Assert.ThrowsAsync<CodedAppException>(() => f.Attachments.PresignAsync(f.Company.Id, f.Owner.Id,
            new PresignUploadRequest("x.gif", "image/gif", null, null, null, FilePurposes.MessageAttachment, wa.Id, 10)));
        var noSticker = await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => f.Attachments.PresignAsync(f.Company.Id, f.Owner.Id,
            new PresignUploadRequest("s.webp", "image/webp", null, null, null, FilePurposes.MessageAttachment, ig.Id, 10, "sticker")));
        var ok = await f.Attachments.PresignAsync(f.Company.Id, f.Owner.Id,
            new PresignUploadRequest("photo.jpg", "image/jpeg", null, null, null, FilePurposes.MessageAttachment, wa.Id, 4 * 1024 * 1024));

        Assert.Equal(("attachment_too_large", "attachment_type_not_allowed", "channel_feature_not_supported"), (tooBig.Code, wrongType.Code, noSticker.Code));
        Assert.StartsWith(f.Company.Id + "/", ok.S3Key);

        // The client lied about the size: confirm re-checks what is actually stored.
        await f.Storage.UploadAsync(ok.S3Key, new byte[6 * 1024 * 1024], "image/jpeg");
        var lied = await Assert.ThrowsAsync<CodedAppException>(() => f.Attachments.ConfirmAsync(f.Company.Id, f.Owner.Id,
            new ConfirmFileRequest(ok.S3Key, "photo.jpg", "image/jpeg", 1000, null, null, null, FilePurposes.MessageAttachment, wa.Id)));
        Assert.Equal("attachment_too_large", lied.Code);
    }

    [Fact]
    public async Task Confirm_RefusesKeysOfOtherCompaniesAndMissingUploads()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");

        await Assert.ThrowsAsync<ForbiddenException>(() => f.Attachments.ConfirmAsync(f.Company.Id, f.Owner.Id,
            new ConfirmFileRequest("other-company/secret.pdf", "x.pdf", "application/pdf", 10, null, null, null, FilePurposes.MessageAttachment, tg.Id)));
        await Assert.ThrowsAsync<ForbiddenException>(() => f.Attachments.ConfirmAsync(f.Company.Id, f.Owner.Id,
            new ConfirmFileRequest(f.Company.Id + "/../other/secret.pdf", "x.pdf", "application/pdf", 10, null, null, null, FilePurposes.MessageAttachment, tg.Id)));
        var missing = await Assert.ThrowsAsync<CodedAppException>(() => f.Attachments.ConfirmAsync(f.Company.Id, f.Owner.Id,
            new ConfirmFileRequest(f.Company.Id + "/never-uploaded.pdf", "x.pdf", "application/pdf", 10, null, null, null, FilePurposes.MessageAttachment, tg.Id)));
        Assert.Equal("upload_not_found", missing.Code);
    }

    [Fact]
    public async Task Confirm_VoiceNote_GetsDurationAndWaveformFromTheTranscoder()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");

        var voice = await f.UploadAsync(tg, "rec.webm", "audio/webm;codecs=opus", kind: "voice");

        Assert.Equal(("Voice", 7, "audio/webm"), (voice.Type, voice.DurationSec, voice.MimeType));
        Assert.Equal(64, Convert.FromBase64String(voice.Waveform!).Length);
    }

    // ---------------------------------------------------------------- sending

    [Fact]
    public async Task Send_Telegram_Photo_WithCaption_StoresTheAttachment_PreviewAndClearsThePendingRow()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");
        var photo = await f.UploadAsync(tg, "cat.jpg", "image/jpeg", 2048);

        var dto = await f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(Text: "look", AttachmentIds: [photo.Id]));

        var sent = Assert.Single(f.Telegram.SentMedia);
        Assert.Equal((TelegramMediaKind.Photo, "look", 2048), (sent.Kind, sent.Caption, sent.Bytes));
        var attachment = Assert.Single(dto.Attachments);
        Assert.Equal(("Image", "image/jpeg", 2048), (attachment.Type, attachment.MimeType, attachment.SizeBytes));
        Assert.Empty(f.Db.Context.PendingAttachments);
        Assert.Equal("look", f.Db.Context.Conversations.Single().LastMessagePreview);

        var photoOnly = await f.UploadAsync(tg, "dog.png", "image/png", 10);
        await f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(AttachmentIds: [photoOnly.Id]));
        Assert.Equal("[Photo]", f.Db.Context.Conversations.Single().LastMessagePreview);
    }

    [Fact]
    public async Task Send_Telegram_Sticker_SendsTheTextSeparately_AndDocumentsAreDocuments()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");
        var sticker = await f.UploadAsync(tg, "s.webp", "image/webp", 100, "sticker");
        var pdf = await f.UploadAsync(tg, "offer.pdf", "application/pdf", 100);

        await f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(Text: "enjoy", AttachmentIds: [sticker.Id]));
        await f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(AttachmentIds: [pdf.Id]));

        Assert.StartsWith("send:555:enjoy", f.Telegram.Calls[0]);
        Assert.Equal([TelegramMediaKind.Sticker, TelegramMediaKind.Document], f.Telegram.SentMedia.Select(m => m.Kind));
        Assert.Null(f.Telegram.SentMedia[0].Caption);
    }

    [Fact]
    public async Task Send_WhatsApp_VoiceNoteIsTranscodedToOgg_ImagesKeepTheirCaption()
    {
        using var f = new Fixture();
        var wa = f.Conv(CommunicationChannel.Whatsapp, "992900000001");
        var voice = await f.UploadAsync(wa, "rec.webm", "audio/webm", 300, "voice", 9);
        var image = await f.UploadAsync(wa, "p.jpg", "image/jpeg", 300);

        await f.Actions.SendAsync(f.Actor, wa.Id, new SendMessageRequest(AttachmentIds: [voice.Id]));
        await f.Actions.SendAsync(f.Actor, wa.Id, new SendMessageRequest(Text: "our menu", AttachmentIds: [image.Id]));

        Assert.Equal(1, f.Transcoder.Converted);
        var first = f.WhatsApp.SentMedia[0];
        Assert.Equal(("audio", "audio/ogg", true, 4), (first.Type, first.Mime, first.Voice, first.Bytes));
        Assert.EndsWith(".ogg", first.FileName);
        var second = f.WhatsApp.SentMedia[1];
        Assert.Equal(("image", "our menu", false), (second.Type, second.Caption, second.Voice));
    }

    [Fact]
    public async Task Send_VoiceWithoutFfmpeg_Fails422_AndTheMessageIsStoredAsFailed()
    {
        using var f = new Fixture();
        var wa = f.Conv(CommunicationChannel.Whatsapp, "992900000001");
        var voice = await f.UploadAsync(wa, "rec.webm", "audio/webm", 300, "voice", 9);
        f.Transcoder.IsAvailable = false;

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => f.Actions.SendAsync(f.Actor, wa.Id, new SendMessageRequest(AttachmentIds: [voice.Id])));

        Assert.Equal("voice_transcoder_unavailable", ex.Code);
        Assert.Empty(f.WhatsApp.SentMedia);
        var failed = f.Db.Context.Communications.Single(m => m.Direction == CommunicationDirection.Outbound);
        Assert.Equal((CommunicationStatus.Failed, "voice_transcoder_unavailable"), (failed.Status, failed.ErrorCode));
        Assert.Single(f.Db.Context.PendingAttachments); // the prepared file survives so the user can retry
    }

    [Fact]
    public async Task Send_Instagram_TextGoesFirst_ThenTheMediaByUrl_AndStickersAreRefused()
    {
        using var f = new Fixture();
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var image = await f.UploadAsync(ig, "p.png", "image/png", 50);

        await f.Actions.SendAsync(f.Actor, ig.Id, new SendMessageRequest(Text: "here", AttachmentIds: [image.Id]));

        Assert.Equal("here", Assert.Single(f.Instagram.SentMessages).Text);
        Assert.StartsWith("attach:igsid-1:image:https://fake-storage.test/download/" + f.Company.Id + "/", Assert.Single(f.Instagram.Calls));
        await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => f.UploadAsync(ig, "s.webp", "image/webp", 10, "sticker"));
    }

    // Instagram only plays aac / m4a / wav / mp4: a browser recording is converted to M4A and sent as "audio".
    [Fact]
    public async Task Send_Instagram_VoiceNoteIsConvertedToM4a_AndAPdfGoesAsAFile()
    {
        using var f = new Fixture();
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var voice = await f.UploadAsync(ig, "rec.webm", "audio/webm", 300, "voice", 5);
        var pdf = await f.UploadAsync(ig, "offer.pdf", "application/pdf", 300);

        await f.Actions.SendAsync(f.Actor, ig.Id, new SendMessageRequest(AttachmentIds: [voice.Id]));
        await f.Actions.SendAsync(f.Actor, ig.Id, new SendMessageRequest(AttachmentIds: [pdf.Id]));

        Assert.Equal(1, f.Transcoder.ConvertedToM4a);
        Assert.Matches("^attach:igsid-1:audio:https://fake-storage.test/download/.+\\.m4a$", f.Instagram.Calls[0]);
        Assert.Matches("^attach:igsid-1:file:https://fake-storage.test/download/.+offer\\.pdf$", f.Instagram.Calls[1]);
    }

    [Fact]
    public async Task Send_OneAttachmentPerMessage_OtherUsersFilesAndExpiredOnesAreRejected()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");
        var a = await f.UploadAsync(tg, "a.pdf", "application/pdf", 10);
        var b = await f.UploadAsync(tg, "b.pdf", "application/pdf", 10);

        var many = await Assert.ThrowsAsync<CodedAppException>(() => f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(AttachmentIds: [a.Id, b.Id])));
        Assert.Equal("too_many_attachments", many.Code);

        var stranger = new ChatActor(f.Company.Id, "someone-else", Role.Owner);
        await Assert.ThrowsAsync<NotFoundException>(() => f.Actions.SendAsync(stranger, tg.Id, new SendMessageRequest(AttachmentIds: [a.Id])));

        f.Db.Context.PendingAttachments.Single(p => p.Id == a.Id).ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        f.Db.Context.SaveChanges();
        var expired = await Assert.ThrowsAsync<CodedAppException>(() => f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(AttachmentIds: [a.Id])));
        Assert.Equal("attachment_expired", expired.Code);
        Assert.Empty(f.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_CaptionOver1024_Telegram_IsRefused()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");
        var photo = await f.UploadAsync(tg, "c.jpg", "image/jpeg", 10);

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(Text: new string('x', 1025), AttachmentIds: [photo.Id])));

        Assert.Equal("caption_too_long", ex.Code);
    }

    // ---------------------------------------------------------------- forward

    [Fact]
    public async Task Forward_ResendsTheOriginalsFile_ToTheTargetChannel_ApplyingItsLimits()
    {
        using var f = new Fixture();
        var tg = f.Conv(CommunicationChannel.Telegram, "555");
        var wa = f.Conv(CommunicationChannel.Whatsapp, "992900000001");
        var ig = f.Conv(CommunicationChannel.Instagram, "igsid-1");
        var gif = await f.UploadAsync(tg, "fun.gif", "image/gif", 100);
        var sent = await f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(Text: "fun", AttachmentIds: [gif.Id]));

        var result = await f.Actions.ForwardAsync(f.Actor, [sent.Id], [wa.Id, ig.Id]);

        // image/gif is not accepted by WhatsApp or Instagram -> both fail with the media rule, nothing is half-sent.
        Assert.Empty(result.Messages);
        Assert.All(result.Failures, x => Assert.Equal("attachment_type_not_allowed", x.Code));
        Assert.Empty(f.WhatsApp.SentMedia);

        var jpg = await f.UploadAsync(tg, "p.jpg", "image/jpeg", 100);
        var photo = await f.Actions.SendAsync(f.Actor, tg.Id, new SendMessageRequest(AttachmentIds: [jpg.Id]));
        var ok = await f.Actions.ForwardAsync(f.Actor, [photo.Id], [wa.Id]);
        Assert.Equal(photo.Id, Assert.Single(ok.Messages).ForwardedFromMessageId);
        Assert.Equal("image", Assert.Single(f.WhatsApp.SentMedia).Type);
    }

    // ---------------------------------------------------------------- rules

    [Theory]
    [InlineData("image/jpeg", null, MessageAttachmentType.Image)]
    [InlineData("video/mp4", null, MessageAttachmentType.Video)]
    [InlineData("audio/ogg", null, MessageAttachmentType.Audio)]
    [InlineData("audio/ogg", "voice", MessageAttachmentType.Voice)]
    [InlineData("image/webp", "sticker", MessageAttachmentType.Sticker)]
    [InlineData("application/pdf", null, MessageAttachmentType.File)]
    [InlineData("image/png", "file", MessageAttachmentType.File)]
    public void Classify_UsesKindThenMime(string mime, string? kind, MessageAttachmentType expected) =>
        Assert.Equal(expected, ChannelMediaRules.Classify(mime, kind));

    [Fact]
    public void AudioWaveform_ScalesPeaksToTheLoudestBar()
    {
        var pcm = new byte[2 * 640];
        BitConverter.GetBytes((short)1000).CopyTo(pcm, 2 * 5);       // quiet first bar
        BitConverter.GetBytes((short)-16000).CopyTo(pcm, 2 * 635);    // loud last bar

        var bars = Convert.FromBase64String(AudioWaveform.FromPcm16(pcm));

        Assert.Equal(AudioWaveform.Bars, bars.Length);
        Assert.Equal(255, bars[^1]);
        Assert.InRange(bars[0], 10, 20);
        Assert.Equal(0, bars[30]);
    }
}
