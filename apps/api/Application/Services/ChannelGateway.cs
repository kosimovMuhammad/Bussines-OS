using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// A file to send with the message (already prepared via the attachment flow). StorageKey is read from our storage.
public record OutboundAttachment(MessageAttachmentType Type, string StorageKey, string MimeType, string FileName, int? DurationSec);

public record OutboundMessage(
    string Text,
    string? ReplyToProviderMessageId = null,
    IReadOnlyList<IReadOnlyList<TelegramButton>>? Buttons = null,
    string? WhatsAppTemplateName = null,
    string? WhatsAppTemplateLanguage = null,
    string? EmailSubject = null,
    OutboundAttachment? Attachment = null,
    IReadOnlyList<ViewModels.WhatsApp.WhatsAppTemplateComponent>? WhatsAppTemplateComponents = null);

// Every provider call the chat needs, behind one seam. The domain services (MessageActionsService, ...) never
// talk to Telegram/Meta/Gmail directly; they ask the gateway, which resolves the right connected account for
// the CONVERSATION (not "whichever is newest") and throws ChannelFeatureNotSupportedException for things the
// provider's API cannot do. Provider failures surface as ExternalServiceException (callers classify them with
// ExternalSendErrorMapper: 401 reconnect, 422 rejected, 429 rate limited, 503 timeout).
public interface IChannelGateway
{
    // Returns the provider's message id (null if the provider returned none). Notes/calls have no provider.
    Task<string?> SendAsync(Conversation conversation, Contact? contact, OutboundMessage message, CancellationToken cancellationToken = default);

    Task EditAsync(Conversation conversation, Communication message, string newText, CancellationToken cancellationToken = default);

    Task DeleteAsync(Conversation conversation, Communication message, CancellationToken cancellationToken = default);

    // emoji == null removes the reaction.
    Task ReactAsync(Conversation conversation, Communication message, string? emoji, CancellationToken cancellationToken = default);
}

public class ChannelGateway(
    IAppDbContext db,
    ITelegramApiClient telegram,
    IWhatsAppClient whatsApp,
    IInstagramApiClient instagram,
    IGmailClient gmail,
    IOutlookClient outlook,
    ITokenCipher tokenCipher,
    IFileStorageService storage,
    IAudioTranscoder transcoder,
    IEnumerable<ISmsProviderClient>? smsClients = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
    IEmailAccessTokens? emailTokens = null) : IChannelGateway
{
    // Telegram refuses deleteMessage for messages older than 48 hours.
    public static readonly TimeSpan TelegramDeleteWindow = TimeSpan.FromHours(48);

    public async Task<string?> SendAsync(Conversation conversation, Contact? contact, OutboundMessage message, CancellationToken cancellationToken = default)
    {
        switch (conversation.Channel)
        {
            case CommunicationChannel.Telegram:
            {
                if (message.Attachment is not null)
                {
                    return await SendTelegramAttachmentAsync(conversation, message, cancellationToken);
                }

                var (token, chatId) = await TelegramTargetAsync(conversation, cancellationToken);
                long? reply = long.TryParse(message.ReplyToProviderMessageId, out var r) ? r : null;
                var id = await telegram.SendMessageAsync(token, chatId, message.Text, reply, message.Buttons, cancellationToken);
                return id?.ToString();
            }

            case CommunicationChannel.Whatsapp:
            {
                if (message.Attachment is not null)
                {
                    return await SendWhatsAppAttachmentAsync(conversation, contact, message, cancellationToken);
                }

                var (account, to) = await WhatsAppTargetAsync(conversation, contact, cancellationToken);
                var token = tokenCipher.Decrypt(account.EncryptedAccessToken);
                if (message.WhatsAppTemplateName is not null)
                {
                    return await whatsApp.SendTemplateMessageAsync(account.PhoneNumberId, token, to, message.WhatsAppTemplateName, message.WhatsAppTemplateLanguage ?? "en", message.WhatsAppTemplateComponents, cancellationToken);
                }

                return message.ReplyToProviderMessageId is { } replyTo
                    ? await whatsApp.SendTextReplyAsync(account.PhoneNumberId, token, to, message.Text, replyTo, cancellationToken)
                    : await whatsApp.SendTextMessageAsync(account.PhoneNumberId, token, to, message.Text, cancellationToken);
            }

            case CommunicationChannel.Instagram:
            {
                if (message.Attachment is not null)
                {
                    return await SendInstagramAttachmentAsync(conversation, message, cancellationToken);
                }

                var (account, igsid) = await InstagramTargetAsync(conversation, cancellationToken);
                var token = tokenCipher.Decrypt(account.EncryptedAccessToken);
                return message.ReplyToProviderMessageId is { } replyTo
                    ? await instagram.SendReplyAsync(token, account.InstagramBusinessAccountId, igsid, message.Text, replyTo, cancellationToken)
                    : await instagram.SendMessageAsync(token, account.InstagramBusinessAccountId, igsid, message.Text, cancellationToken);
            }

            case CommunicationChannel.Email:
            {
                if (message.Attachment is not null)
                {
                    throw new ChannelFeatureNotSupportedException("Email", "send_attachment");
                }

                var to = contact?.Email ?? (conversation.ExternalThreadId.Contains('@') ? conversation.ExternalThreadId : null)
                    ?? throw ConversationSendability.ReadOnly(ConversationSendability.NoEmailAddress);
                var connection = await db.OAuthConnections.IgnoreQueryFilters()
                        .Where(c => c.CompanyId == conversation.CompanyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft))
                        .OrderBy(c => c.EmailSyncError == EmailAccessTokens.ReconnectRequired).ThenByDescending(c => c.Id == conversation.ChannelAccountId).ThenByDescending(c => c.UpdatedAt)
                        .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new BadRequestException("No email account connected. Connect Gmail/Outlook in Settings first");
                var subject = string.IsNullOrWhiteSpace(message.EmailSubject) ? "(no subject)" : message.EmailSubject;
                Task<string?> Send(string accessToken) => connection.Provider == OAuthProvider.Google
                    ? gmail.SendEmailAsync(accessToken, to, subject, message.Text, cancellationToken)
                    : outlook.SendEmailAsync(accessToken, to, subject, message.Text, cancellationToken);

                if (emailTokens is null)
                {
                    return await Send(tokenCipher.Decrypt(connection.EncryptedAccessToken));
                }

                // Access tokens live ~1 h: refresh before expiry, and once more if the provider still says 401.
                try
                {
                    return await Send(await emailTokens.GetAsync(connection, cancellationToken: cancellationToken));
                }
                catch (ExternalServiceException ex) when (ex.ProviderStatusCode == 401)
                {
                    return await Send(await emailTokens.GetAsync(connection, forceRefresh: true, cancellationToken));
                }
            }

            case CommunicationChannel.Sms:
            {
                if (message.Attachment is not null)
                {
                    throw new ChannelFeatureNotSupportedException("Sms", "send_attachment");
                }

                if (message.Text.Length > 1000)
                {
                    throw new CodedAppException("sms_too_long", "An SMS can have at most 1000 characters.", 422);
                }

                var account = await db.SmsAccounts.IgnoreQueryFilters()
                        .Where(a => a.CompanyId == conversation.CompanyId && a.IsActive)
                        .OrderByDescending(a => a.Id == conversation.ChannelAccountId).ThenByDescending(a => a.CreatedAt)
                        .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new BadRequestException("No SMS gateway connected. Connect one in Settings first");
                var client = smsClients?.FirstOrDefault(c => c.Provider == account.Provider)
                    ?? throw new ChannelFeatureNotSupportedException("Sms", "provider_" + account.Provider);
                var phone = conversation.ExternalThreadId.StartsWith("legacy:", StringComparison.Ordinal) ? contact?.Phone : conversation.ExternalThreadId;
                var to = string.IsNullOrWhiteSpace(phone) ? throw ConversationSendability.ReadOnly(ConversationSendability.NoPhoneNumber) : SmsPhone.Normalize(phone);
                var credentials = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(tokenCipher.Decrypt(account.EncryptedCredentials)) ?? [];
                var publicUrl = configuration?["PUBLIC_URL"]?.TrimEnd('/');
                var callback = string.IsNullOrEmpty(publicUrl) ? null : $"{publicUrl}/webhooks/sms/{account.WebhookSecret}";
                return (await client.SendAsync(credentials, account.SenderId, to, message.Text, callback, cancellationToken)).MessageId;
            }

            case CommunicationChannel.ManualNote or CommunicationChannel.PhoneCall:
                return null; // internal only - nothing leaves the CRM

            default:
                throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "send");
        }
    }

    public async Task EditAsync(Conversation conversation, Communication message, string newText, CancellationToken cancellationToken = default)
    {
        if (conversation.Channel != CommunicationChannel.Telegram)
        {
            throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "edit_for_customer");
        }

        var (token, chatId) = await TelegramTargetAsync(conversation, cancellationToken);
        var hasMedia = message.Attachments.Count > 0 && message.Attachments.Any(a => a.Type != MessageAttachmentType.Sticker);
        await telegram.EditMessageTextAsync(token, chatId, RequireTelegramMessageId(message), newText, hasMedia, cancellationToken);
    }

    public async Task DeleteAsync(Conversation conversation, Communication message, CancellationToken cancellationToken = default)
    {
        if (conversation.Channel != CommunicationChannel.Telegram)
        {
            throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "delete_for_customer");
        }

        if (DateTime.UtcNow - message.Timestamp > TelegramDeleteWindow)
        {
            throw new CodedAppException("telegram_delete_window_expired", "Telegram only allows deleting messages sent in the last 48 hours.", 422);
        }

        var (token, chatId) = await TelegramTargetAsync(conversation, cancellationToken);
        await telegram.DeleteMessageAsync(token, chatId, RequireTelegramMessageId(message), cancellationToken);
    }

    public async Task ReactAsync(Conversation conversation, Communication message, string? emoji, CancellationToken cancellationToken = default)
    {
        switch (conversation.Channel)
        {
            case CommunicationChannel.Telegram:
            {
                var (token, chatId) = await TelegramTargetAsync(conversation, cancellationToken);
                await telegram.SetReactionAsync(token, chatId, RequireTelegramMessageId(message), emoji, cancellationToken);
                return;
            }

            case CommunicationChannel.Whatsapp:
            {
                // Meta: reactions can only be sent to messages RECEIVED from the customer.
                if (message.Direction != CommunicationDirection.Inbound)
                {
                    throw new CodedAppException("whatsapp_react_inbound_only", "WhatsApp only allows reacting to messages received from the customer.", 422);
                }

                var contact = conversation.ContactId is null ? null : await db.Contacts.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == conversation.CompanyId, cancellationToken);
                var (account, to) = await WhatsAppTargetAsync(conversation, contact, cancellationToken);
                await whatsApp.SendReactionAsync(account.PhoneNumberId, tokenCipher.Decrypt(account.EncryptedAccessToken), to, message.ProviderMessageId ?? throw MissingProviderId(), emoji, cancellationToken);
                return;
            }

            case CommunicationChannel.Instagram:
            {
                var (account, igsid) = await InstagramTargetAsync(conversation, cancellationToken);
                await instagram.ReactAsync(tokenCipher.Decrypt(account.EncryptedAccessToken), account.InstagramBusinessAccountId, igsid, message.ProviderMessageId ?? throw MissingProviderId(), emoji, cancellationToken);
                return;
            }

            default:
                throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "react");
        }
    }

    // ---------------------------------------------------------------- attachments

    private async Task<string?> SendTelegramAttachmentAsync(Conversation conversation, OutboundMessage message, CancellationToken cancellationToken)
    {
        var attachment = message.Attachment!;
        var (token, chatId) = await TelegramTargetAsync(conversation, cancellationToken);
        var (bytes, mime, fileName) = await LoadAsync(attachment, cancellationToken);
        long? reply = long.TryParse(message.ReplyToProviderMessageId, out var r) ? r : null;

        var kind = attachment.Type switch
        {
            MessageAttachmentType.Image => mime == "image/gif" ? TelegramMediaKind.Document : TelegramMediaKind.Photo,
            MessageAttachmentType.Video => TelegramMediaKind.Video,
            MessageAttachmentType.Audio => TelegramMediaKind.Audio,
            MessageAttachmentType.Voice => TelegramMediaKind.Voice,
            MessageAttachmentType.Sticker => TelegramMediaKind.Sticker,
            _ => TelegramMediaKind.Document,
        };

        if (kind == TelegramMediaKind.Voice && mime is not ("audio/ogg" or "audio/mpeg" or "audio/mp4" or "audio/x-m4a" or "audio/m4a"))
        {
            (bytes, mime, fileName) = await ToOggOpusAsync(bytes, fileName, cancellationToken);
        }

        // Stickers carry no caption: the text, if any, goes out first as its own message.
        var caption = message.Text;
        if (kind == TelegramMediaKind.Sticker && !string.IsNullOrWhiteSpace(caption))
        {
            await telegram.SendMessageAsync(token, chatId, caption, reply, null, cancellationToken);
            caption = string.Empty;
            reply = null;
        }

        EnsureCaption(caption);
        var id = await telegram.SendMediaAsync(token, chatId, kind, bytes, fileName, mime, string.IsNullOrWhiteSpace(caption) ? null : caption, reply, attachment.DurationSec, cancellationToken);
        return id?.ToString();
    }

    private async Task<string?> SendWhatsAppAttachmentAsync(Conversation conversation, Contact? contact, OutboundMessage message, CancellationToken cancellationToken)
    {
        var attachment = message.Attachment!;
        var (account, to) = await WhatsAppTargetAsync(conversation, contact, cancellationToken);
        var token = tokenCipher.Decrypt(account.EncryptedAccessToken);
        var (bytes, mime, fileName) = await LoadAsync(attachment, cancellationToken);

        var isVoice = attachment.Type == MessageAttachmentType.Voice;
        if (isVoice && mime != "audio/ogg")
        {
            (bytes, mime, fileName) = await ToOggOpusAsync(bytes, fileName, cancellationToken);
        }

        var type = attachment.Type switch
        {
            MessageAttachmentType.Image => "image",
            MessageAttachmentType.Video => "video",
            MessageAttachmentType.Audio or MessageAttachmentType.Voice => "audio",
            MessageAttachmentType.Sticker => "sticker",
            _ => "document",
        };

        // Only image/video/document have captions; audio and stickers get the text as a separate message first.
        var caption = message.Text;
        string? replyTo = message.ReplyToProviderMessageId;
        if (type is "audio" or "sticker" && !string.IsNullOrWhiteSpace(caption))
        {
            await (replyTo is null
                ? whatsApp.SendTextMessageAsync(account.PhoneNumberId, token, to, caption, cancellationToken)
                : whatsApp.SendTextReplyAsync(account.PhoneNumberId, token, to, caption, replyTo, cancellationToken));
            caption = string.Empty;
            replyTo = null;
        }

        EnsureCaption(caption);
        return await whatsApp.SendMediaMessageAsync(account.PhoneNumberId, token, to, type, bytes, mime, fileName,
            string.IsNullOrWhiteSpace(caption) ? null : caption, isVoice, replyTo, cancellationToken);
    }

    private async Task<string?> SendInstagramAttachmentAsync(Conversation conversation, OutboundMessage message, CancellationToken cancellationToken)
    {
        var attachment = message.Attachment!;
        var (account, igsid) = await InstagramTargetAsync(conversation, cancellationToken);
        var token = tokenCipher.Decrypt(account.EncryptedAccessToken);

        // Instagram has no caption: text goes first as its own message. The media is fetched by Meta from a
        // download URL of our storage, so it must be publicly reachable (S3, or PUBLIC_URL in development).
        string? replyTo = message.ReplyToProviderMessageId;
        if (!string.IsNullOrWhiteSpace(message.Text))
        {
            await (replyTo is null
                ? instagram.SendMessageAsync(token, account.InstagramBusinessAccountId, igsid, message.Text, cancellationToken)
                : instagram.SendReplyAsync(token, account.InstagramBusinessAccountId, igsid, message.Text, replyTo, cancellationToken));
            replyTo = null;
        }

        var type = attachment.Type switch
        {
            MessageAttachmentType.Image => "image",
            MessageAttachmentType.Video => "video",
            MessageAttachmentType.Audio or MessageAttachmentType.Voice => "audio",
            _ => "file",
        };

        var key = attachment.StorageKey;
        if (attachment.Type == MessageAttachmentType.Voice && !IsInstagramAudio(attachment.MimeType))
        {
            // A browser recording is webm/ogg; Instagram only plays aac / m4a / wav / mp4 - convert and store a copy.
            var (bytes, _, fileName) = await LoadAsync(attachment, cancellationToken);
            var m4a = (transcoder.IsAvailable ? await transcoder.ToM4aAsync(bytes, cancellationToken) : null)
                ?? throw new CodedAppException("voice_transcoder_unavailable", "Instagram voice messages must be M4A and the server could not convert this recording (ffmpeg missing or failed).", 422);
            key = storage.BuildKey(conversation.CompanyId, "out-" + ChannelMediaRules.SafeFileName(Path.ChangeExtension(fileName, ".m4a")));
            await storage.UploadAsync(key, m4a, "audio/mp4", cancellationToken);
        }

        return await instagram.SendAttachmentAsync(token, account.InstagramBusinessAccountId, igsid, type, storage.GetExternalDownloadUrl(key), replyTo, cancellationToken);
    }

    private static bool IsInstagramAudio(string mime) =>
        ChannelMediaRules.Normalize(mime) is "audio/aac" or "audio/mp4" or "audio/x-m4a" or "audio/m4a" or "audio/wav" or "audio/x-wav";

    private async Task<(byte[] Bytes, string Mime, string FileName)> LoadAsync(OutboundAttachment attachment, CancellationToken cancellationToken)
    {
        var bytes = await storage.DownloadAsync(attachment.StorageKey, cancellationToken)
            ?? throw new CodedAppException("attachment_missing", "The attachment file is no longer in storage.", 422);
        return (bytes, ChannelMediaRules.Normalize(attachment.MimeType), attachment.FileName);
    }

    // Voice notes need OGG/Opus on WhatsApp (and Telegram unless MP3/M4A): convert with ffmpeg or say clearly why not.
    private async Task<(byte[] Bytes, string Mime, string FileName)> ToOggOpusAsync(byte[] input, string fileName, CancellationToken cancellationToken)
    {
        var converted = transcoder.IsAvailable ? await transcoder.ToOggOpusAsync(input, cancellationToken) : null;
        return converted is null
            ? throw new CodedAppException("voice_transcoder_unavailable", "Voice notes must be OGG/Opus and the server could not convert this recording (ffmpeg missing or failed).", 422)
            : (converted, "audio/ogg", Path.ChangeExtension(fileName, ".ogg"));
    }

    private static void EnsureCaption(string? caption)
    {
        if (caption is { Length: > 1024 })
        {
            throw new CodedAppException("caption_too_long", "A caption can have at most 1024 characters.", 422);
        }
    }

    // ---------------------------------------------------------------- recipients / accounts

    private async Task<(string BotToken, long ChatId)> TelegramTargetAsync(Conversation conversation, CancellationToken cancellationToken)
    {
        var links = await ConversationSendability.LoadTelegramLinksAsync(db, conversation.CompanyId, conversation.Id, conversation.ContactId, cancellationToken);
        var link = ConversationSendability.ResolveTelegramLink(conversation, links, out var resolvedChat);
        var chatId = resolvedChat ?? throw ConversationSendability.ReadOnly(ConversationSendability.NoTelegramChat);

        var linkAccountId = link?.TelegramAccountId;
        var account = await db.TelegramAccounts.IgnoreQueryFilters()
            .Where(a => a.CompanyId == conversation.CompanyId && a.IsActive)
            .OrderByDescending(a => a.Id == conversation.ChannelAccountId).ThenByDescending(a => a.Id == linkAccountId).ThenByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("No Telegram bot connected. Connect a Telegram bot in Settings first");
        return (tokenCipher.Decrypt(account.EncryptedBotToken), chatId);
    }

    private async Task<(WhatsAppAccount Account, string To)> WhatsAppTargetAsync(Conversation conversation, Contact? contact, CancellationToken cancellationToken)
    {
        var account = await db.WhatsAppAccounts.IgnoreQueryFilters()
            .Where(a => a.CompanyId == conversation.CompanyId && a.IsActive)
            .OrderByDescending(a => a.Id == conversation.ChannelAccountId).ThenByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("No WhatsApp account connected. Connect WhatsApp Business in Settings first");

        var phone = conversation.ExternalThreadId.StartsWith("legacy:", StringComparison.Ordinal) ? contact?.Phone : conversation.ExternalThreadId;
        if (string.IsNullOrWhiteSpace(phone))
        {
            throw ConversationSendability.ReadOnly(ConversationSendability.NoPhoneNumber);
        }

        return (account, WhatsAppPhoneNumberNormalizer.NormalizeForWhatsApp(phone));
    }

    private async Task<(InstagramAccount Account, string Igsid)> InstagramTargetAsync(Conversation conversation, CancellationToken cancellationToken)
    {
        var account = await db.InstagramAccounts.IgnoreQueryFilters()
            .Where(a => a.CompanyId == conversation.CompanyId && a.IsActive)
            .OrderByDescending(a => a.Id == conversation.ChannelAccountId).ThenByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new BadRequestException("No Instagram account connected. Connect Instagram in Settings first");

        var igsid = conversation.ExternalThreadId;
        if (igsid.StartsWith("legacy:", StringComparison.Ordinal))
        {
            igsid = await db.InstagramConversationLinks.IgnoreQueryFilters()
                .Where(l => l.CompanyId == conversation.CompanyId && l.ConversationId == conversation.Id)
                .Select(l => l.InstagramScopedId).FirstOrDefaultAsync(cancellationToken)
                ?? throw ConversationSendability.ReadOnly(ConversationSendability.NoInstagramRecipient);
        }

        return (account, igsid);
    }

    private static long RequireTelegramMessageId(Communication message) =>
        long.TryParse(message.ProviderMessageId, out var id) ? id : throw MissingProviderId();

    private static Exception MissingProviderId() =>
        new CodedAppException("message_not_delivered", "This message was never delivered to the provider, so it cannot be changed there.", 422);
}
