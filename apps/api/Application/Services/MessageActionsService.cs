using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

// Who is acting. Role decides the supervisor-only actions (delete someone else's message, reports).
public record ChatActor(string CompanyId, string UserId, Role Role)
{
    public bool IsSupervisor => Role is Role.Owner or Role.Admin;
}

public interface IMessageActionsService
{
    Task<MessageDto> SendAsync(ChatActor actor, string conversationId, SendMessageRequest request, CancellationToken cancellationToken = default);
    Task<MessageActionResultDto> EditAsync(ChatActor actor, string messageId, string text, CancellationToken cancellationToken = default);
    Task<MessageActionResultDto> DeleteAsync(ChatActor actor, string messageId, string scope, CancellationToken cancellationToken = default);
    Task<BulkDeleteResultDto> BulkDeleteAsync(ChatActor actor, IReadOnlyList<string> ids, string scope, CancellationToken cancellationToken = default);
    Task<MessageActionResultDto> PinAsync(ChatActor actor, string messageId, bool pin, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MessageDto>> ListPinnedAsync(ChatActor actor, string conversationId, CancellationToken cancellationToken = default);
    Task<ForwardResultDto> ForwardAsync(ChatActor actor, IReadOnlyList<string> messageIds, IReadOnlyList<string> targetConversationIds, CancellationToken cancellationToken = default);
    Task<MessageActionResultDto> ReactAsync(ChatActor actor, string messageId, string emoji, CancellationToken cancellationToken = default);
    Task<MessageActionResultDto> UnreactAsync(ChatActor actor, string messageId, string? emoji, CancellationToken cancellationToken = default);
    Task<MessageReportDto> ReportAsync(ChatActor actor, string messageId, ReportMessageRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MessageReportDto>> ListReportsAsync(ChatActor actor, QueryReportsRequest query, CancellationToken cancellationToken = default);
    Task ResolveReportAsync(ChatActor actor, string reportId, CancellationToken cancellationToken = default);
}

// Everything a CRM user can DO to a message: send, edit, delete, pin, forward, react, report.
//
//  * The CRM change always applies; provider propagation is best-effort and reported in ProviderSyncDto, so a
//    Telegram outage never loses a local edit/delete. Sends are the exception - a message that could not be
//    delivered is stored as Failed and the classified error (401/422/429/503) is thrown.
//  * Unsupported provider features are never silently skipped for SEND-type actions (they throw 422
//    channel_feature_not_supported); for edit/delete/react the response says provider_sync = not_supported.
//  * Visibility is checked first through db.Conversations (query filter), so an invisible conversation or
//    message is a 404; every query also carries an explicit CompanyId.
public class MessageActionsService(
    IAppDbContext db,
    IChannelGateway gateway,
    IFileStorageService storage,
    IMessageAttachmentService attachments,
    IRealtimeNotifier notifier,
    IAuditLogService auditLog,
    ILogger<MessageActionsService> logger,
    IWhatsAppTemplateService? whatsAppTemplates = null,
    IGifProvider? gifs = null,
    IRemoteImageDownloader? gifDownloader = null) : IMessageActionsService
{
    private static readonly TimeSpan WhatsAppWindow = TimeSpan.FromHours(24);

    // ------------------------------------------------------------------ send

    public async Task<MessageDto> SendAsync(ChatActor actor, string conversationId, SendMessageRequest request, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireConversationAsync(actor, conversationId, cancellationToken);
        var message = await SendCoreAsync(actor, conversation, request, forwardedFrom: null, cancellationToken);
        return await ToDtoAsync(actor, conversation, message, cancellationToken);
    }

    private async Task<Communication> SendCoreAsync(
        ChatActor actor, Conversation conversation, SendMessageRequest request, string? forwardedFrom, CancellationToken cancellationToken, MessageAttachment? forwardedAttachment = null)
    {
        if (conversation.IsBlocked)
        {
            throw new CodedAppException("conversation_blocked", "This conversation is blocked. An Owner or Admin must unblock it first.", 403);
        }

        var caps = ChannelCapabilities.For(conversation.Channel);
        var contact = await LoadContactAsync(conversation, cancellationToken);
        await ConversationSendability.EnsureSendableAsync(db, conversation, contact, cancellationToken);

        // Files prepared via /files/presign (purpose=message-attachment) or, when forwarding, the original's file.
        var pendingFiles = request.AttachmentIds is { Count: > 0 }
            ? await attachments.ResolveForSendAsync(actor.CompanyId, actor.UserId, conversation, request.AttachmentIds, cancellationToken)
            : [];
        var outgoing = pendingFiles.Select(p => new MessageAttachment
        {
            CompanyId = actor.CompanyId, Type = p.Type, StorageKey = p.StorageKey, MimeType = p.MimeType, SizeBytes = p.SizeBytes,
            FileName = p.FileName, DurationSec = p.DurationSec, Waveform = p.Waveform, Width = p.Width, Height = p.Height,
        }).ToList();
        if (!string.IsNullOrWhiteSpace(request.StickerId))
        {
            var sticker = StickerCatalog.Find(request.StickerId) ?? throw new NotFoundException("Sticker not found");
            var size = await storage.GetSizeAsync(sticker.StorageKey, cancellationToken)
                ?? throw new CodedAppException("sticker_not_available", "The sticker is not available yet, try again in a minute.", 422);
            ChannelMediaRules.EnsureAllowed(conversation.Channel, MessageAttachmentType.Sticker, "image/webp", size);
            outgoing.Add(new MessageAttachment
            {
                CompanyId = actor.CompanyId, Type = MessageAttachmentType.Sticker, StorageKey = sticker.StorageKey, MimeType = "image/webp",
                SizeBytes = size, FileName = sticker.Id + ".webp", Width = StickerCatalog.Size, Height = StickerCatalog.Size,
            });
        }

        if (!string.IsNullOrWhiteSpace(request.GifUrl))
        {
            if (gifs is null || !gifs.IsConfigured || gifDownloader is null)
            {
                throw new CodedAppException("gifs_not_configured", "GIF sending is not configured on this server.", 422);
            }

            if (!caps.CanSendGif)
            {
                throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "send_gif");
            }

            if (!GifUrlPolicy.IsAllowed(request.GifUrl))
            {
                throw new CodedAppException("gif_url_not_allowed", "Only GIFs from the GIF picker can be sent.", 422);
            }

            const long maxGifBytes = 16L * 1024 * 1024;
            var gif = await gifDownloader.DownloadFileAsync(request.GifUrl, maxGifBytes, cancellationToken)
                ?? throw new CodedAppException("gif_download_failed", "The GIF could not be downloaded.", 422);
            var gifMime = ChannelMediaRules.Normalize(gif.MimeType);
            var gifType = ChannelMediaRules.Classify(gifMime, null);
            ChannelMediaRules.EnsureAllowed(conversation.Channel, gifType, gifMime, gif.Content.LongLength);
            var gifName = "gif-" + Guid.NewGuid().ToString("N")[..12] + (gifMime == "image/gif" ? ".gif" : ".mp4");
            var gifKey = storage.BuildKey(actor.CompanyId, gifName);
            await storage.UploadAsync(gifKey, gif.Content, gifMime, cancellationToken);
            outgoing.Add(new MessageAttachment
            {
                CompanyId = actor.CompanyId, Type = gifType, StorageKey = gifKey, MimeType = gifMime, SizeBytes = gif.Content.LongLength, FileName = gifName,
            });
        }

        if (forwardedAttachment is not null && forwardedAttachment.Type != MessageAttachmentType.Link)
        {
            ChannelMediaRules.EnsureAllowed(conversation.Channel, forwardedAttachment.Type, forwardedAttachment.MimeType, forwardedAttachment.SizeBytes);
            outgoing.Add(new MessageAttachment
            {
                CompanyId = actor.CompanyId, Type = forwardedAttachment.Type, StorageKey = forwardedAttachment.StorageKey, MimeType = forwardedAttachment.MimeType,
                SizeBytes = forwardedAttachment.SizeBytes, FileName = forwardedAttachment.FileName, DurationSec = forwardedAttachment.DurationSec,
                Waveform = forwardedAttachment.Waveform, Width = forwardedAttachment.Width, Height = forwardedAttachment.Height,
            });
        }

        var text = request.Text;
        if (!string.IsNullOrWhiteSpace(request.TemplateId))
        {
            var template = await db.Templates.IgnoreQueryFilters()
                .FirstOrDefaultAsync(t => t.Id == request.TemplateId && t.CompanyId == actor.CompanyId && t.IsActive, cancellationToken)
                ?? throw new NotFoundException("Template not found");
            text = TemplateResolver.Resolve(template.Content, TemplateValues(contact));
        }

        if (string.IsNullOrWhiteSpace(text) && request.WhatsAppTemplate is null && outgoing.Count == 0)
        {
            throw new BadRequestException("Message is empty");
        }

        text ??= string.Empty;
        if (request.Buttons is { Count: > 0 } && conversation.Channel != CommunicationChannel.Telegram)
        {
            throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "buttons");
        }

        Communication? replyTo = null;
        if (!string.IsNullOrWhiteSpace(request.ReplyToMessageId))
        {
            if (!caps.CanReply)
            {
                throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "reply");
            }

            replyTo = await db.Communications.FirstOrDefaultAsync(
                m => m.Id == request.ReplyToMessageId && m.ConversationId == conversation.Id && m.CompanyId == actor.CompanyId, cancellationToken)
                ?? throw new NotFoundException("Message to reply to not found");
        }

        if (conversation.Channel == CommunicationChannel.Whatsapp && request.WhatsAppTemplate is null)
        {
            // Meta: outside the 24h customer service window only approved templates may be sent.
            var lastInbound = await db.Communications
                .Where(m => m.ConversationId == conversation.Id && m.CompanyId == actor.CompanyId && m.Direction == CommunicationDirection.Inbound && m.DeletedAt == null)
                .OrderByDescending(m => m.Timestamp).Select(m => (DateTime?)m.Timestamp).FirstOrDefaultAsync(cancellationToken);
            if (lastInbound is null || DateTime.UtcNow - lastInbound.Value > WhatsAppWindow)
            {
                throw new CodedAppException("whatsapp_window_expired",
                    "The 24-hour WhatsApp window is closed. Send an approved template message instead.", 422);
            }
        }
        else if (request.WhatsAppTemplate is not null && conversation.Channel != CommunicationChannel.Whatsapp)
        {
            throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "whatsapp_template");
        }

        ResolvedWhatsAppTemplate? resolvedTemplate = null;
        if (request.WhatsAppTemplate is { HasParameters: true } templateRef && whatsAppTemplates is not null)
        {
            resolvedTemplate = await whatsAppTemplates.ResolveAsync(actor.CompanyId, conversation.ChannelAccountId, templateRef, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
            {
                text = resolvedTemplate.RenderedText;
            }
        }

        var buttonRows = request.Buttons?.Select(r => (IReadOnlyList<TelegramButton>)r.Select(b => new TelegramButton(b.Text, b.Url, b.CallbackData)).ToList()).ToList();
        var communication = new Communication
        {
            CompanyId = actor.CompanyId,
            ContactId = conversation.ContactId,
            Channel = conversation.Channel,
            Direction = CommunicationDirection.Outbound,
            Content = conversation.Channel == CommunicationChannel.Email && !string.IsNullOrWhiteSpace(request.Subject) ? $"{request.Subject}\n\n{text}" : text,
            Status = CommunicationStatus.Queued,
            SenderUserId = actor.UserId,
            ReplyToCommunicationId = replyTo?.Id,
            ForwardedFromCommunicationId = forwardedFrom,
            ButtonsJson = request.Buttons is { Count: > 0 } ? JsonSerializer.Serialize(request.Buttons, ConversationsService.ButtonJson) : null,
        };
        if (request.WhatsAppTemplate is not null && string.IsNullOrWhiteSpace(communication.Content))
        {
            communication.Content = $"[Template: {request.WhatsAppTemplate.Name}]";
        }

        foreach (var file in outgoing)
        {
            communication.Attachments.Add(file);
        }

        conversation.IsArchived = false;
        ConversationWriter.Record(conversation, communication);
        db.Communications.Add(communication);

        try
        {
            communication.ProviderMessageId = await gateway.SendAsync(conversation, contact, new OutboundMessage(
                text, replyTo?.ProviderMessageId, buttonRows,
                request.WhatsAppTemplate?.Name, request.WhatsAppTemplate?.LanguageCode, request.Subject,
                outgoing.Count == 0 ? null : new OutboundAttachment(outgoing[0].Type, outgoing[0].StorageKey, outgoing[0].MimeType, outgoing[0].FileName ?? "file", outgoing[0].DurationSec),
                resolvedTemplate?.Components),
                cancellationToken);
            communication.Status = CommunicationStatus.Sent;
            db.PendingAttachments.RemoveRange(pendingFiles);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            communication.Status = CommunicationStatus.Failed;
            communication.ErrorCode = ErrorCodeOf(ex);
            await db.SaveChangesAsync(cancellationToken);
            await PublishAsync(conversation, contact, "MessageCreated", await ToDtoAsync(actor, conversation, communication, cancellationToken), cancellationToken);
            logger.LogInformation(ex, "Unified send failed: conversation={ConversationId} channel={Channel}", conversation.Id, conversation.Channel);
            throw ex switch
            {
                ExternalServiceException ese => ExternalSendErrorMapper.Map(conversation.Channel.ToString(), ese),
                CodedAppException or BadRequestException or NotFoundException or UnauthorizedAppException or RateLimitedException or ServiceUnavailableException => ex,
                _ => new ExternalServiceException($"Failed to send {conversation.Channel} message"),
            };
        }

        await db.SaveChangesAsync(cancellationToken);
        await PublishAsync(conversation, contact, "MessageCreated", await ToDtoAsync(actor, conversation, communication, cancellationToken), cancellationToken);
        await PublishAsync(conversation, contact, "ConversationUpdated", ConversationsService.ToUpdateDto(conversation, contact, communication, storage), cancellationToken);
        await NotifyLegacyAsync(conversation, contact, communication, cancellationToken);
        return communication;
    }

    // ------------------------------------------------------------------ edit

    public async Task<MessageActionResultDto> EditAsync(ChatActor actor, string messageId, string text, CancellationToken cancellationToken = default)
    {
        var (message, conversation) = await LoadAsync(actor, messageId, cancellationToken);
        if (message.DeletedAt is not null)
        {
            throw new CodedAppException("message_deleted", "This message was deleted.", 422);
        }

        if (message.Direction != CommunicationDirection.Outbound || message.SenderUserId is null)
        {
            throw new CodedAppException("message_not_editable", "Only messages sent from the CRM can be edited.", 422);
        }

        if (message.SenderUserId != actor.UserId && !actor.IsSupervisor)
        {
            throw new ForbiddenException("You can only edit your own messages");
        }

        if (message.Content == text)
        {
            return new MessageActionResultDto(await ToDtoAsync(actor, conversation, message, cancellationToken), new ProviderSyncDto("skipped"));
        }

        db.CommunicationEdits.Add(new CommunicationEdit
        {
            CompanyId = actor.CompanyId, CommunicationId = message.Id, PreviousContent = message.Content, EditedByUserId = actor.UserId,
        });
        message.Content = text;
        message.EditedAt = DateTime.UtcNow;
        if (conversation.LastMessageId == message.Id)
        {
            conversation.LastMessagePreview = InboundMessagePreview.Truncate(text);
        }

        var sync = await SyncAsync(ChannelCapabilities.For(conversation.Channel).CanEditForCustomer, message,
            () => gateway.EditAsync(conversation, message, text, cancellationToken));
        await db.SaveChangesAsync(cancellationToken);

        var dto = await ToDtoAsync(actor, conversation, message, cancellationToken);
        await PublishAsync(conversation, "MessageUpdated", dto, cancellationToken);
        return new MessageActionResultDto(dto, sync);
    }

    // ------------------------------------------------------------------ delete

    public async Task<MessageActionResultDto> DeleteAsync(ChatActor actor, string messageId, string scope, CancellationToken cancellationToken = default)
    {
        var (message, conversation) = await LoadAsync(actor, messageId, cancellationToken);
        switch (scope?.ToLowerInvariant())
        {
            case "local":
                // "Delete for me": only this user stops seeing it. Nothing is broadcast, nothing leaves the CRM.
                if (!await db.MessageHiddenForUsers.AnyAsync(h => h.CommunicationId == message.Id && h.UserId == actor.UserId, cancellationToken))
                {
                    db.MessageHiddenForUsers.Add(new MessageHiddenForUser { CompanyId = actor.CompanyId, CommunicationId = message.Id, UserId = actor.UserId });
                    await db.SaveChangesAsync(cancellationToken);
                }

                return new MessageActionResultDto(await ToDtoAsync(actor, conversation, message, cancellationToken), new ProviderSyncDto("skipped"));

            case "everyone":
                if (conversation.Channel is CommunicationChannel.Email or CommunicationChannel.Sms)
                {
                    // Mail and SMS cannot be recalled; the CRM copy can only be hidden for yourself.
                    throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "delete_for_everyone");
                }

                if (message.DeletedAt is not null)
                {
                    return new MessageActionResultDto(await ToDtoAsync(actor, conversation, message, cancellationToken), new ProviderSyncDto("skipped"));
                }

                var mine = message.Direction == CommunicationDirection.Outbound && message.SenderUserId == actor.UserId;
                if (!mine && !actor.IsSupervisor)
                {
                    throw new ForbiddenException("You can only delete your own messages for everyone");
                }

                message.DeletedAt = DateTime.UtcNow;
                message.DeletedScope = DeletedScope.Everyone;
                message.DeletedByUserId = actor.UserId;
                message.IsPinned = false;
                message.PinnedAt = null;
                message.PinnedByUserId = null;

                var sync = await SyncAsync(ChannelCapabilities.For(conversation.Channel).CanDeleteForCustomer, message,
                    () => gateway.DeleteAsync(conversation, message, cancellationToken));
                auditLog.Log(actor.CompanyId, actor.UserId, "message.deleted_for_everyone", "Communication", message.Id, new { conversation.Channel, ProviderSync = sync.Status });
                await db.SaveChangesAsync(cancellationToken);

                var dto = await ToDtoAsync(actor, conversation, message, cancellationToken);
                await PublishAsync(conversation, "MessageDeleted", dto, cancellationToken);
                return new MessageActionResultDto(dto, sync);

            default:
                throw new BadRequestException("scope must be 'local' or 'everyone'");
        }
    }

    public async Task<BulkDeleteResultDto> BulkDeleteAsync(ChatActor actor, IReadOnlyList<string> ids, string scope, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0 || ids.Count > 100)
        {
            throw new BadRequestException("Provide between 1 and 100 message ids");
        }

        var items = new List<BulkDeleteItemDto>();
        foreach (var id in ids.Distinct())
        {
            try
            {
                var result = await DeleteAsync(actor, id, scope, cancellationToken);
                items.Add(new BulkDeleteItemDto(id, true, null, result.ProviderSync));
            }
            catch (Exception ex) when (ex is NotFoundException or ForbiddenException or CodedAppException or BadRequestException)
            {
                // One bad id never aborts the others (they are independent, already-applied deletes stay applied).
                items.Add(new BulkDeleteItemDto(id, false, ErrorCodeOf(ex), null));
                db.ChangeTracker.Clear();
            }
        }

        return new BulkDeleteResultDto(items);
    }

    // ------------------------------------------------------------------ pin

    public async Task<MessageActionResultDto> PinAsync(ChatActor actor, string messageId, bool pin, CancellationToken cancellationToken = default)
    {
        var (message, conversation) = await LoadAsync(actor, messageId, cancellationToken);
        if (message.DeletedAt is not null)
        {
            throw new CodedAppException("message_deleted", "This message was deleted.", 422);
        }

        if (message.IsPinned != pin)
        {
            message.IsPinned = pin;
            message.PinnedAt = pin ? DateTime.UtcNow : null;
            message.PinnedByUserId = pin ? actor.UserId : null;
            await db.SaveChangesAsync(cancellationToken);
        }

        var dto = await ToDtoAsync(actor, conversation, message, cancellationToken);
        await PublishAsync(conversation, "MessagePinned", new { conversationId = conversation.Id, messageId = message.Id, isPinned = message.IsPinned, pinnedAt = message.PinnedAt, pinnedByUserId = message.PinnedByUserId, message = dto }, cancellationToken);
        // Pins are a CRM feature: no provider (including Telegram private chats) is told.
        return new MessageActionResultDto(dto, new ProviderSyncDto("skipped"));
    }

    public async Task<IReadOnlyList<MessageDto>> ListPinnedAsync(ChatActor actor, string conversationId, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireConversationAsync(actor, conversationId, cancellationToken);
        var rows = await db.Communications.Include(m => m.Attachments).Include(m => m.Reactions).Include(m => m.SenderUser)
            .AsSplitQuery()
            .Where(m => m.ConversationId == conversation.Id && m.CompanyId == actor.CompanyId && m.IsPinned && m.DeletedAt == null
                && !db.MessageHiddenForUsers.Any(h => h.CommunicationId == m.Id && h.UserId == actor.UserId))
            .OrderByDescending(m => m.PinnedAt).ToListAsync(cancellationToken);
        var result = new List<MessageDto>();
        foreach (var row in rows)
        {
            result.Add(await ToDtoAsync(actor, conversation, row, cancellationToken));
        }

        return result;
    }

    // ------------------------------------------------------------------ forward

    public async Task<ForwardResultDto> ForwardAsync(ChatActor actor, IReadOnlyList<string> messageIds, IReadOnlyList<string> targetConversationIds, CancellationToken cancellationToken = default)
    {
        if (messageIds.Count is 0 or > 50 || targetConversationIds.Count is 0 or > 20)
        {
            throw new BadRequestException("Provide 1-50 messages and 1-20 target conversations");
        }

        var sources = new List<Communication>();
        foreach (var id in messageIds.Distinct())
        {
            var (source, _) = await LoadAsync(actor, id, cancellationToken);
            if (source.DeletedAt is not null)
            {
                throw new CodedAppException("message_deleted", "A deleted message cannot be forwarded.", 422);
            }

            sources.Add(source);
        }

        sources = sources.OrderBy(m => m.Timestamp).ThenBy(m => m.Id).ToList();
        var forwarded = new List<MessageDto>();
        var failures = new List<ForwardFailureDto>();

        foreach (var targetId in targetConversationIds.Distinct())
        {
            Conversation target;
            try
            {
                target = await RequireConversationAsync(actor, targetId, cancellationToken);
            }
            catch (NotFoundException)
            {
                failures.AddRange(sources.Select(s => new ForwardFailureDto(targetId, s.Id, "conversation_not_found", "Conversation not found")));
                continue;
            }

            foreach (var source in sources)
            {
                try
                {
                    var sent = await SendCoreAsync(actor, target, new SendMessageRequest(Text: source.Content), forwardedFrom: source.Id, cancellationToken, source.Attachments.FirstOrDefault());
                    forwarded.Add(await ToDtoAsync(actor, target, sent, cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(new ForwardFailureDto(targetId, source.Id, ErrorCodeOf(ex), ex.Message));
                }
            }
        }

        return new ForwardResultDto(forwarded, failures);
    }

    // ------------------------------------------------------------------ reactions

    public async Task<MessageActionResultDto> ReactAsync(ChatActor actor, string messageId, string emoji, CancellationToken cancellationToken = default)
    {
        var (message, conversation) = await LoadAsync(actor, messageId, cancellationToken);
        RequireReactable(message, conversation);

        // A CRM user holds one reaction per message (Telegram-style): reacting again replaces the previous one.
        var mine = await db.MessageReactions.Where(r => r.CommunicationId == message.Id && r.UserId == actor.UserId).ToListAsync(cancellationToken);
        db.MessageReactions.RemoveRange(mine.Where(r => r.Emoji != emoji));
        if (mine.All(r => r.Emoji != emoji))
        {
            db.MessageReactions.Add(new MessageReaction { CompanyId = actor.CompanyId, CommunicationId = message.Id, UserId = actor.UserId, Emoji = emoji });
        }

        await db.SaveChangesAsync(cancellationToken);
        return await FinishReactionAsync(actor, conversation, message, cancellationToken);
    }

    public async Task<MessageActionResultDto> UnreactAsync(ChatActor actor, string messageId, string? emoji, CancellationToken cancellationToken = default)
    {
        var (message, conversation) = await LoadAsync(actor, messageId, cancellationToken);
        RequireReactable(message, conversation);

        var mine = await db.MessageReactions.Where(r => r.CommunicationId == message.Id && r.UserId == actor.UserId && (emoji == null || r.Emoji == emoji)).ToListAsync(cancellationToken);
        db.MessageReactions.RemoveRange(mine);
        await db.SaveChangesAsync(cancellationToken);
        return await FinishReactionAsync(actor, conversation, message, cancellationToken);
    }

    private static void RequireReactable(Communication message, Conversation conversation)
    {
        if (message.DeletedAt is not null)
        {
            throw new CodedAppException("message_deleted", "This message was deleted.", 422);
        }

        if (!ChannelCapabilities.For(conversation.Channel).CanReact)
        {
            throw new ChannelFeatureNotSupportedException(conversation.Channel.ToString(), "react");
        }
    }

    private async Task<MessageActionResultDto> FinishReactionAsync(ChatActor actor, Conversation conversation, Communication message, CancellationToken cancellationToken)
    {
        // What the PROVIDER should show: the newest reaction any CRM user still has on the message (all CRM users
        // share one provider identity), or none.
        var current = await db.MessageReactions.Where(r => r.CommunicationId == message.Id && r.UserId != null)
            .OrderByDescending(r => r.CreatedAt).Select(r => r.Emoji).FirstOrDefaultAsync(cancellationToken);

        var caps = ChannelCapabilities.For(conversation.Channel);
        var sync = await SyncAsync(caps.CanReact, message, () => gateway.ReactAsync(conversation, message, current, cancellationToken));

        db.ChangeTracker.Clear();
        (message, conversation) = await LoadAsync(actor, message.Id, cancellationToken);
        var dto = await ToDtoAsync(actor, conversation, message, cancellationToken);
        await PublishAsync(conversation, "ReactionChanged", new { conversationId = conversation.Id, messageId = message.Id, reactions = dto.Reactions }, cancellationToken);
        return new MessageActionResultDto(dto, sync);
    }

    // ------------------------------------------------------------------ reports

    public async Task<MessageReportDto> ReportAsync(ChatActor actor, string messageId, ReportMessageRequest request, CancellationToken cancellationToken = default)
    {
        var (message, conversation) = await LoadAsync(actor, messageId, cancellationToken);
        if (message.Direction != CommunicationDirection.Inbound)
        {
            throw new CodedAppException("only_customer_messages_can_be_reported", "Only messages from the customer can be reported.", 422);
        }

        var report = new MessageReport
        {
            CompanyId = actor.CompanyId, CommunicationId = message.Id, ConversationId = conversation.Id,
            ReporterUserId = actor.UserId, Reason = request.Reason.Trim(), SenderBlocked = request.BlockSender,
        };
        db.MessageReports.Add(report);
        if (request.BlockSender && !conversation.IsBlocked)
        {
            conversation.IsBlocked = true;
            conversation.BlockedAt = DateTime.UtcNow;
            conversation.BlockedByUserId = actor.UserId;
        }

        auditLog.Log(actor.CompanyId, actor.UserId, "message.reported", "Communication", message.Id, new { conversation.Channel, request.BlockSender });
        await db.SaveChangesAsync(cancellationToken);
        if (request.BlockSender)
        {
            await PublishAsync(conversation, "ConversationUpdated", new { conversationId = conversation.Id, isBlocked = true }, cancellationToken);
        }

        var reporter = await db.Users.Where(u => u.Id == actor.UserId).Select(u => u.Name).FirstOrDefaultAsync(cancellationToken);
        return ToReportDto(report, conversation, message, reporter ?? string.Empty, null);
    }

    public async Task<IReadOnlyList<MessageReportDto>> ListReportsAsync(ChatActor actor, QueryReportsRequest query, CancellationToken cancellationToken = default)
    {
        if (!actor.IsSupervisor)
        {
            throw new ForbiddenException("Only an Owner or Admin can review message reports");
        }

        var reports = db.MessageReports.Where(r => r.CompanyId == actor.CompanyId);
        if (query.Resolved is { } resolved)
        {
            reports = resolved ? reports.Where(r => r.ResolvedAt != null) : reports.Where(r => r.ResolvedAt == null);
        }

        var rows = await reports.Include(r => r.ReporterUser).Include(r => r.Communication)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Skip(Math.Max(0, query.Offset)).Take(Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 200)).ToListAsync(cancellationToken);

        var conversationIds = rows.Select(r => r.ConversationId).Distinct().ToList();
        var conversations = await db.Conversations.Include(c => c.Contact).Where(c => c.CompanyId == actor.CompanyId && conversationIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        return rows.Select(r => ToReportDto(r, conversations.GetValueOrDefault(r.ConversationId), r.Communication, r.ReporterUser.Name, r.ResolvedAt)).ToList();
    }

    public async Task ResolveReportAsync(ChatActor actor, string reportId, CancellationToken cancellationToken = default)
    {
        if (!actor.IsSupervisor)
        {
            throw new ForbiddenException("Only an Owner or Admin can review message reports");
        }

        var report = await db.MessageReports.FirstOrDefaultAsync(r => r.Id == reportId && r.CompanyId == actor.CompanyId, cancellationToken)
            ?? throw new NotFoundException("Report not found");
        report.ResolvedAt ??= DateTime.UtcNow;
        report.ResolvedByUserId = actor.UserId;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static MessageReportDto ToReportDto(MessageReport r, Conversation? conversation, Communication message, string reporterName, DateTime? resolvedAt) => new(
        r.Id, r.CommunicationId, r.ConversationId, conversation is null ? string.Empty : ConversationsService.DisplayName(conversation, conversation.Contact),
        message.DeletedAt is not null ? string.Empty : InboundMessagePreview.Truncate(message.Content), r.ReporterUserId, reporterName, r.Reason, r.SenderBlocked, r.CreatedAt, resolvedAt);

    // ------------------------------------------------------------------ helpers

    private async Task<Conversation> RequireConversationAsync(ChatActor actor, string conversationId, CancellationToken cancellationToken) =>
        await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == actor.CompanyId, cancellationToken)
        ?? throw new NotFoundException("Conversation not found");

    private async Task<(Communication Message, Conversation Conversation)> LoadAsync(ChatActor actor, string messageId, CancellationToken cancellationToken)
    {
        var message = await db.Communications.Include(m => m.Attachments).Include(m => m.Reactions).Include(m => m.SenderUser)
            .AsSplitQuery()
            .FirstOrDefaultAsync(m => m.Id == messageId && m.CompanyId == actor.CompanyId, cancellationToken)
            ?? throw new NotFoundException("Message not found");
        var conversation = await RequireConversationAsync(actor, message.ConversationId ?? string.Empty, cancellationToken);
        var hidden = await db.MessageHiddenForUsers.AnyAsync(h => h.CommunicationId == message.Id && h.UserId == actor.UserId, cancellationToken);
        if (hidden)
        {
            throw new NotFoundException("Message not found");
        }

        return (message, conversation);
    }

    private Task<Contact?> LoadContactAsync(Conversation conversation, CancellationToken cancellationToken) =>
        conversation.ContactId is null
            ? Task.FromResult<Contact?>(null)
            : db.Contacts.FirstOrDefaultAsync(c => c.Id == conversation.ContactId && c.CompanyId == conversation.CompanyId, cancellationToken);

    private static Dictionary<string, string?> TemplateValues(Contact? contact) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["firstName"] = contact?.FirstName,
        ["lastName"] = contact?.LastName,
        ["name"] = contact is null ? null : $"{contact.FirstName} {contact.LastName}".Trim(),
        ["email"] = contact?.Email,
        ["phone"] = contact?.Phone,
        ["companyName"] = contact?.CompanyName,
    };

    // Runs a provider call and turns the outcome into a ProviderSyncDto without ever throwing: the CRM change is
    // already decided, the provider is best-effort.
    private async Task<ProviderSyncDto> SyncAsync(bool supported, Communication message, Func<Task> call)
    {
        if (!supported)
        {
            return new ProviderSyncDto("not_supported", "channel_feature_not_supported");
        }

        if (string.IsNullOrEmpty(message.ProviderMessageId) || message.Status is CommunicationStatus.Failed or CommunicationStatus.Queued)
        {
            return new ProviderSyncDto("skipped", "message_not_delivered");
        }

        try
        {
            await call();
            return new ProviderSyncDto("synced");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Provider sync failed for message {MessageId}", message.Id);
            return new ProviderSyncDto("failed", ErrorCodeOf(ex));
        }
    }

    // Stable machine-readable code for UI translation.
    public static string ErrorCodeOf(Exception ex) => ex switch
    {
        CodedAppException coded => coded.Code,
        ExternalServiceException { IsTimeout: true } => "provider_unavailable",
        ExternalServiceException ext when ProviderErrors.IsOutsideWindow(ext) => "outside_messaging_window",
        ExternalServiceException ext when ProviderErrors.IsUnauthorized(ext) => "provider_unauthorized",
        ExternalServiceException { ProviderStatusCode: 429 } => "provider_rate_limited",
        ExternalServiceException => "provider_rejected",
        NotFoundException => "not_found",
        ForbiddenException => "forbidden",
        BadRequestException => "bad_request",
        _ => "error",
    };

    private async Task<MessageDto> ToDtoAsync(ChatActor actor, Conversation conversation, Communication message, CancellationToken cancellationToken)
    {
        var contact = await LoadContactAsync(conversation, cancellationToken);
        var replies = new Dictionary<string, Communication>();
        if (message.ReplyToCommunicationId is not null)
        {
            var original = await db.Communications.Include(m => m.Attachments).Include(m => m.SenderUser)
                .FirstOrDefaultAsync(m => m.Id == message.ReplyToCommunicationId && m.CompanyId == actor.CompanyId, cancellationToken);
            if (original is not null)
            {
                replies[original.Id] = original;
            }
        }

        if (message.SenderUserId is not null && message.SenderUser is null)
        {
            message.SenderUser = await db.Users.FirstOrDefaultAsync(u => u.Id == message.SenderUserId, cancellationToken);
        }

        return ConversationsService.MapMessage(message, actor.UserId, ConversationsService.DisplayName(conversation, contact), replies, storage);
    }

    private Task PublishAsync(Conversation conversation, string name, object payload, CancellationToken cancellationToken) =>
        PublishAsync(conversation, null, name, payload, cancellationToken, loadContact: true);

    private Task PublishAsync(Conversation conversation, Contact? contact, string name, object payload, CancellationToken cancellationToken) =>
        PublishAsync(conversation, contact, name, payload, cancellationToken, loadContact: false);

    private async Task PublishAsync(Conversation conversation, Contact? contact, string name, object payload, CancellationToken cancellationToken, bool loadContact)
    {
        if (loadContact)
        {
            contact = await LoadContactAsync(conversation, cancellationToken);
        }

        try
        {
            await notifier.PublishAsync(new ChatEvent(conversation.CompanyId, conversation.Id, contact?.BranchId, conversation.ContactId is null, name, payload, conversation.AssignedUserId), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A realtime hiccup must never fail an action that already committed.
            logger.LogWarning(ex, "Publishing {Event} for conversation {ConversationId} failed", name, conversation.Id);
        }
    }

    // The pre-existing single-event feed keeps working for older frontends.
    private async Task NotifyLegacyAsync(Conversation conversation, Contact? contact, Communication communication, CancellationToken cancellationToken)
    {
        try
        {
            var dto = CommunicationDtoMapper.ToDto(communication, contact);
            if (contact is null)
            {
                await notifier.NotifyCompanyLevelCommunicationAsync(conversation.CompanyId, dto, cancellationToken);
            }
            else
            {
                await notifier.NotifyNewCommunicationAsync(conversation.CompanyId, contact.BranchId, dto, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Legacy newCommunication push failed for {MessageId}", communication.Id);
        }
    }
}
