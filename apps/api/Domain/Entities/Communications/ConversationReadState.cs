using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// Per-user read marker. Unread count = this user's visible inbound messages in the conversation
// that sort after LastReadMessageId by (Timestamp, Id).
public class ConversationReadState : ITenantScoped
{
    public string ConversationId { get; set; } = string.Empty;
    public Conversation Conversation { get; set; } = null!;
    public string UserId { get; set; } = string.Empty;
    public User User { get; set; } = null!;
    public string CompanyId { get; set; } = string.Empty;
    public string? LastReadMessageId { get; set; }
    public DateTime LastReadAt { get; set; } = DateTime.UtcNow;
}
