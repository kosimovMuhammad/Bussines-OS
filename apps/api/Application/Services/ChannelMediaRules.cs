using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Services;

// Per-channel limits for OUTBOUND attachments, taken from the providers' current documentation (2026-11-06, see
// docs/CHANNEL_CAPABILITIES.md). Checked when a file is prepared (presign/confirm) and again when the message is
// sent, so an oversized or unsupported file fails with a clear 422 instead of a vague provider error.
public static class ChannelMediaRules
{
    private const long MB = 1024 * 1024;

    // kind = what the client says it is ("voice", "sticker", "file"...), mime = what it is made of.
    public static MessageAttachmentType Classify(string mimeType, string? kind)
    {
        var mime = Normalize(mimeType);
        switch (kind?.ToLowerInvariant())
        {
            case "voice" when mime.StartsWith("audio/", StringComparison.Ordinal) || mime == "video/webm":
                return MessageAttachmentType.Voice;
            case "sticker":
                return MessageAttachmentType.Sticker;
            case "file":
                return MessageAttachmentType.File;
        }

        return mime switch
        {
            _ when mime.StartsWith("image/", StringComparison.Ordinal) && mime != "image/svg+xml" => MessageAttachmentType.Image,
            _ when mime.StartsWith("video/", StringComparison.Ordinal) => MessageAttachmentType.Video,
            _ when mime.StartsWith("audio/", StringComparison.Ordinal) => MessageAttachmentType.Audio,
            _ => MessageAttachmentType.File,
        };
    }

    public static string Normalize(string mimeType) => mimeType.Split(';')[0].Trim().ToLowerInvariant();

    // Largest file this channel accepts for that kind of attachment; 0 = not supported at all.
    public static long MaxBytes(CommunicationChannel channel, MessageAttachmentType type) => (channel, type) switch
    {
        (CommunicationChannel.Telegram, MessageAttachmentType.Image) => 10 * MB,
        (CommunicationChannel.Telegram, MessageAttachmentType.Video or MessageAttachmentType.Audio or MessageAttachmentType.File or MessageAttachmentType.Voice) => 50 * MB,
        (CommunicationChannel.Telegram, MessageAttachmentType.Sticker) => 1 * MB,

        (CommunicationChannel.Whatsapp, MessageAttachmentType.Image) => 5 * MB,
        (CommunicationChannel.Whatsapp, MessageAttachmentType.Video or MessageAttachmentType.Audio or MessageAttachmentType.Voice) => 16 * MB,
        (CommunicationChannel.Whatsapp, MessageAttachmentType.File) => 100 * MB,
        (CommunicationChannel.Whatsapp, MessageAttachmentType.Sticker) => 500 * 1024, // animated WebP; static is 100 KB

        (CommunicationChannel.Instagram, MessageAttachmentType.Image) => 8 * MB,
        (CommunicationChannel.Instagram, MessageAttachmentType.Video or MessageAttachmentType.Audio or MessageAttachmentType.File or MessageAttachmentType.Voice) => 25 * MB,

        _ => 0,
    };

    private static readonly HashSet<string> TelegramPhotos = ["image/jpeg", "image/png", "image/webp", "image/gif"];
    private static readonly HashSet<string> WhatsAppImages = ["image/jpeg", "image/png", "image/webp"];
    private static readonly HashSet<string> WhatsAppVideos = ["video/mp4", "video/3gpp"];
    private static readonly HashSet<string> WhatsAppAudios = ["audio/aac", "audio/amr", "audio/mpeg", "audio/mp4", "audio/x-m4a", "audio/m4a", "audio/ogg"];
    private static readonly HashSet<string> WhatsAppDocuments =
    [
        "application/pdf", "text/plain", "application/msword", "application/vnd.ms-excel", "application/vnd.ms-powerpoint",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    ];
    private static readonly HashSet<string> InstagramImages = ["image/jpeg", "image/png"];
    private static readonly HashSet<string> InstagramVideos = ["video/mp4", "video/ogg", "video/x-msvideo", "video/quicktime", "video/webm"];
    private static readonly HashSet<string> InstagramAudios = ["audio/aac", "audio/mp4", "audio/x-m4a", "audio/m4a", "audio/wav", "audio/x-wav"];

    // Throws a 422 with a stable code: channel_feature_not_supported | attachment_type_not_allowed | attachment_too_large.
    public static void EnsureAllowed(CommunicationChannel channel, MessageAttachmentType type, string mimeType, long sizeBytes)
    {
        var limit = MaxBytes(channel, type);
        if (limit == 0)
        {
            throw new ChannelFeatureNotSupportedException(channel.ToString(), $"send_{type.ToString().ToLowerInvariant()}");
        }

        var mime = Normalize(mimeType);
        var typeOk = (channel, type) switch
        {
            (CommunicationChannel.Telegram, MessageAttachmentType.Image) => TelegramPhotos.Contains(mime),
            (CommunicationChannel.Telegram, MessageAttachmentType.Sticker) => mime is "image/webp" or "application/x-tgsticker" or "video/webm",
            (CommunicationChannel.Whatsapp, MessageAttachmentType.Image) => WhatsAppImages.Contains(mime),
            (CommunicationChannel.Whatsapp, MessageAttachmentType.Video) => WhatsAppVideos.Contains(mime),
            // Voice may arrive as webm/mp4 recorded by the browser; it is transcoded to OGG/Opus before sending.
            (CommunicationChannel.Whatsapp, MessageAttachmentType.Voice) => mime.StartsWith("audio/", StringComparison.Ordinal) || mime == "video/webm",
            (CommunicationChannel.Whatsapp, MessageAttachmentType.Audio) => WhatsAppAudios.Contains(mime),
            (CommunicationChannel.Whatsapp, MessageAttachmentType.File) => WhatsAppDocuments.Contains(mime),
            (CommunicationChannel.Whatsapp, MessageAttachmentType.Sticker) => mime == "image/webp",
            (CommunicationChannel.Instagram, MessageAttachmentType.Image) => InstagramImages.Contains(mime),
            (CommunicationChannel.Instagram, MessageAttachmentType.Video) => InstagramVideos.Contains(mime),
            (CommunicationChannel.Instagram, MessageAttachmentType.Audio) => InstagramAudios.Contains(mime),
            (CommunicationChannel.Instagram, MessageAttachmentType.File) => mime == "application/pdf",
            // A browser recording (webm/ogg) is converted to M4A before it goes out.
            (CommunicationChannel.Instagram, MessageAttachmentType.Voice) => mime.StartsWith("audio/", StringComparison.Ordinal) || mime == "video/webm",
            (CommunicationChannel.Telegram, MessageAttachmentType.Voice) => mime.StartsWith("audio/", StringComparison.Ordinal) || mime == "video/webm",
            _ => true,
        };

        if (!typeOk)
        {
            throw new CodedAppException("attachment_type_not_allowed", $"{channel} does not accept {mime} as {type.ToString().ToLowerInvariant()}.", 422);
        }

        if (sizeBytes > limit)
        {
            throw new CodedAppException("attachment_too_large", $"{channel} accepts at most {limit / MB:0.#} MB for this kind of file.", 422);
        }
    }

    public static string SafeFileName(string? name)
    {
        var cleaned = string.Concat((name ?? "file").Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c != '/' && c != '\\')).Trim();
        return cleaned.Length == 0 ? "file" : cleaned.Length > 120 ? cleaned[^120..] : cleaned;
    }
}
