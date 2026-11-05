using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

// Turns a file a customer sent into one of OUR stored files + a MessageAttachment row (not yet attached to a
// message). Provider links expire (Telegram ~1h, Meta minutes), so inbound media is copied into our storage as
// soon as the webhook is processed. A file that cannot be fetched (too big for the Bot API's 20 MB, expired, deleted)
// still gets a row - with an empty StorageKey and the provider's file id - so the chat shows a placeholder instead
// of silently dropping the attachment.
public interface IInboundMediaStore
{
    Task<MessageAttachment> SaveAsync(
        string companyId, MessageAttachmentType type, byte[]? content, string mimeType, string? fileName,
        int? durationSec, int? width, int? height, string? providerFileId, CancellationToken cancellationToken = default);

    MessageAttachment Link(string companyId, string url, string? title);
}

public class InboundMediaStore(IFileStorageService storage, ILogger<InboundMediaStore> logger) : IInboundMediaStore
{
    public async Task<MessageAttachment> SaveAsync(
        string companyId, MessageAttachmentType type, byte[]? content, string mimeType, string? fileName,
        int? durationSec, int? width, int? height, string? providerFileId, CancellationToken cancellationToken = default)
    {
        var mime = ChannelMediaRules.Normalize(mimeType);
        var attachment = new MessageAttachment
        {
            CompanyId = companyId, Type = type, MimeType = mime, FileName = fileName is null ? null : ChannelMediaRules.SafeFileName(fileName),
            DurationSec = durationSec, Width = width, Height = height, ProviderFileId = providerFileId, SizeBytes = content?.LongLength ?? 0,
        };

        if (content is { Length: > 0 })
        {
            var key = storage.BuildKey(companyId, "in-" + ChannelMediaRules.SafeFileName(fileName ?? DefaultName(type, mime)));
            try
            {
                await storage.UploadAsync(key, content, mime, cancellationToken);
                attachment.StorageKey = key;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Storage hiccup: keep the message, show a placeholder (no file bytes are logged).
                logger.LogWarning(ex, "Could not store an inbound {Type} attachment", type);
                attachment.SizeBytes = 0;
            }
        }

        return attachment;
    }

    public MessageAttachment Link(string companyId, string url, string? title) => new()
    {
        CompanyId = companyId, Type = MessageAttachmentType.Link, LinkUrl = url, LinkTitle = title, MimeType = "text/uri-list",
    };

    private static string DefaultName(MessageAttachmentType type, string mime)
    {
        var ext = mime switch
        {
            "image/jpeg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp", "image/gif" => ".gif",
            "video/mp4" => ".mp4", "video/webm" => ".webm", "audio/ogg" => ".ogg", "audio/mpeg" => ".mp3", "audio/mp4" => ".m4a",
            "application/pdf" => ".pdf", _ => string.Empty,
        };
        return type.ToString().ToLowerInvariant() + ext;
    }
}
