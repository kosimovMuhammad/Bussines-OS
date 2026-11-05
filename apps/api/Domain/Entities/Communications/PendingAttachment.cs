using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// A file the user uploaded for a message they have not sent yet (POST /files/presign purpose=message-attachment, then
// confirm). Sending the message turns it into a MessageAttachment and deletes this row; unused ones expire.
public class PendingAttachment : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string UploadedByUserId { get; set; } = string.Empty;
    // The conversation it was prepared for (the limits depend on its channel). Null = any conversation.
    public string? ConversationId { get; set; }
    public MessageAttachmentType Type { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public string? FileName { get; set; }
    public long SizeBytes { get; set; }
    public int? DurationSec { get; set; }
    public string? Waveform { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddHours(24);
}
