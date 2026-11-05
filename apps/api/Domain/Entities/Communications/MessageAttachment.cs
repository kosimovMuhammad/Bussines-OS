using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

public class MessageAttachment : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string CommunicationId { get; set; } = string.Empty;
    public Communication Communication { get; set; } = null!;
    public MessageAttachmentType Type { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string? FileName { get; set; }
    public int? DurationSec { get; set; }
    // Voice-message amplitude samples, base64-encoded bytes.
    public string? Waveform { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    // Provider-side file handle (Telegram file_id, WhatsApp media id) so the file can be re-fetched.
    public string? ProviderFileId { get; set; }

    // Type == Link only.
    public string? LinkUrl { get; set; }
    public string? LinkTitle { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
