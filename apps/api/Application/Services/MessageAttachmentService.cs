using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Files;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public interface IMessageAttachmentService
{
    Task<PresignUploadResponse> PresignAsync(string companyId, string userId, PresignUploadRequest request, CancellationToken cancellationToken = default);

    Task<PendingAttachmentDto> ConfirmAsync(string companyId, string userId, ConfirmFileRequest request, CancellationToken cancellationToken = default);

    // The prepared files for a send, validated against the conversation's channel. Throws 404/422 with stable codes.
    Task<IReadOnlyList<PendingAttachment>> ResolveForSendAsync(string companyId, string userId, Conversation conversation, IReadOnlyList<string> ids, CancellationToken cancellationToken = default);
}

// Two-step upload for chat attachments, same shape as the existing file flow: presign (checks type/size limits of the
// conversation's channel up front) -> client PUTs to storage -> confirm (re-checks the REAL stored size, derives
// duration/waveform for voice notes) -> the returned id goes into SendMessageRequest.attachmentIds.
public class MessageAttachmentService(IAppDbContext db, IFileStorageService storage, IAudioTranscoder transcoder) : IMessageAttachmentService
{
    // One attachment per message: Telegram/WhatsApp/Instagram each take one media item per API call, and a chat
    // bubble with several provider messages could not be edited/deleted/reacted to as one unit.
    public const int MaxPerMessage = 1;

    public async Task<PresignUploadResponse> PresignAsync(string companyId, string userId, PresignUploadRequest request, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireConversationAsync(companyId, request.ConversationId, cancellationToken);
        var type = ChannelMediaRules.Classify(request.MimeType, request.Kind);
        ChannelMediaRules.EnsureAllowed(conversation.Channel, type, request.MimeType, request.SizeBytes ?? 0);

        var key = storage.BuildKey(companyId, "msg-" + ChannelMediaRules.SafeFileName(request.Filename));
        try
        {
            return new PresignUploadResponse(storage.GetPresignedUploadUrl(key, request.MimeType), key);
        }
        catch (InvalidOperationException ex)
        {
            throw new ExternalServiceException($"File storage is not available: {ex.Message}");
        }
    }

    public async Task<PendingAttachmentDto> ConfirmAsync(string companyId, string userId, ConfirmFileRequest request, CancellationToken cancellationToken = default)
    {
        var conversation = await RequireConversationAsync(companyId, request.ConversationId, cancellationToken);

        // The key must be one WE issued for this company - never let a client claim someone else's object.
        if (!request.S3Key.StartsWith(companyId + "/", StringComparison.Ordinal) || request.S3Key.Contains(".."))
        {
            throw new ForbiddenException("Invalid file key");
        }

        var size = await storage.GetSizeAsync(request.S3Key, cancellationToken)
            ?? throw new CodedAppException("upload_not_found", "The file was not uploaded.", 422);
        var type = ChannelMediaRules.Classify(request.MimeType, request.Kind);
        ChannelMediaRules.EnsureAllowed(conversation.Channel, type, request.MimeType, size);

        var duration = request.DurationSec;
        var waveform = request.Waveform;
        if (type == MessageAttachmentType.Voice && (duration is null || waveform is null) && transcoder.IsAvailable)
        {
            var bytes = await storage.DownloadAsync(request.S3Key, cancellationToken);
            var info = bytes is null ? null : await transcoder.AnalyzeAsync(bytes, cancellationToken);
            if (info is not null)
            {
                duration ??= info.DurationSec;
                waveform ??= info.Waveform;
            }
        }

        var pending = new PendingAttachment
        {
            CompanyId = companyId,
            UploadedByUserId = userId,
            ConversationId = conversation.Id,
            Type = type,
            StorageKey = request.S3Key,
            MimeType = ChannelMediaRules.Normalize(request.MimeType),
            FileName = ChannelMediaRules.SafeFileName(request.Filename),
            SizeBytes = size,
            DurationSec = duration,
            Waveform = waveform,
            Width = request.Width,
            Height = request.Height,
        };
        db.PendingAttachments.Add(pending);
        await db.SaveChangesAsync(cancellationToken);

        return new PendingAttachmentDto(
            pending.Id, pending.Type.ToString(), pending.FileName!, pending.MimeType, pending.SizeBytes, pending.DurationSec, pending.Waveform,
            pending.Width, pending.Height, storage.GetPresignedDownloadUrl(pending.StorageKey), pending.ExpiresAt);
    }

    public async Task<IReadOnlyList<PendingAttachment>> ResolveForSendAsync(string companyId, string userId, Conversation conversation, IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count > MaxPerMessage)
        {
            throw new CodedAppException("too_many_attachments", $"Send {MaxPerMessage} attachment per message.", 422);
        }

        var now = DateTime.UtcNow;
        var found = await db.PendingAttachments
            .Where(a => a.CompanyId == companyId && a.UploadedByUserId == userId && ids.Contains(a.Id))
            .ToListAsync(cancellationToken);
        var ordered = new List<PendingAttachment>();
        foreach (var id in ids)
        {
            var pending = found.FirstOrDefault(a => a.Id == id)
                ?? throw new NotFoundException("Attachment not found");
            if (pending.ExpiresAt < now)
            {
                throw new CodedAppException("attachment_expired", "The attachment expired, upload it again.", 422);
            }

            if (pending.ConversationId is not null && pending.ConversationId != conversation.Id)
            {
                throw new CodedAppException("attachment_for_other_conversation", "This attachment was prepared for another conversation.", 422);
            }

            ChannelMediaRules.EnsureAllowed(conversation.Channel, pending.Type, pending.MimeType, pending.SizeBytes);
            ordered.Add(pending);
        }

        return ordered;
    }

    private async Task<Conversation> RequireConversationAsync(string companyId, string? conversationId, CancellationToken cancellationToken) =>
        await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId && c.CompanyId == companyId, cancellationToken)
        ?? throw new NotFoundException("Conversation not found");
}
