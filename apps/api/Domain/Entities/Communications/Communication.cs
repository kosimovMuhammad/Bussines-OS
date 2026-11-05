using BusinessOS.Domain.Interfaces;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Domain.Entities;

public class Communication : IContactBranchScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string? ContactId { get; set; }
    public Contact? Contact { get; set; }

    // Nullable only while legacy rows are being backfilled; a later migration makes it required.
    public string? ConversationId { get; set; }
    public Conversation? Conversation { get; set; }

    public CommunicationChannel Channel { get; set; }
    public CommunicationDirection Direction { get; set; }
    public string Content { get; set; } = string.Empty;

    // Legacy, unused. Superseded by MessageAttachment; the column is dropped in a later cleanup migration.
    public string? AttachmentsJson { get; set; }
    public ICollection<MessageAttachment> Attachments { get; set; } = new List<MessageAttachment>();
    public ICollection<MessageReaction> Reactions { get; set; } = new List<MessageReaction>();

    // Provider's id for this message. Unique per (CompanyId, Channel, ConversationId) - Telegram
    // message ids are only unique within a chat.
    public string? ProviderMessageId { get; set; }
    public CommunicationStatus Status { get; set; } = CommunicationStatus.Received;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    // Outbound: the CRM user who sent it. Inbound: the provider-side sender id (Telegram user id,
    // IGSID, phone, email address).
    public string? SenderUserId { get; set; }
    public User? SenderUser { get; set; }
    public string? SenderExternalId { get; set; }

    public string? ReplyToCommunicationId { get; set; }
    public string? ForwardedFromCommunicationId { get; set; }

    public DateTime? EditedAt { get; set; }

    public DateTime? DeletedAt { get; set; }
    public DeletedScope? DeletedScope { get; set; }
    public string? DeletedByUserId { get; set; }

    public bool IsPinned { get; set; }
    public DateTime? PinnedAt { get; set; }
    public string? PinnedByUserId { get; set; }

    public DateTime? DeliveredAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public string? ErrorCode { get; set; }

    public AiSummary? AiSummary { get; set; }
}
