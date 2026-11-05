using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// A CRM user flagged a customer message (spam / abuse / wrong recipient...). Reviewed by Owner/Admin.
public class MessageReport : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string CommunicationId { get; set; } = string.Empty;
    public Communication Communication { get; set; } = null!;
    public string ConversationId { get; set; } = string.Empty;
    public string ReporterUserId { get; set; } = string.Empty;
    public User ReporterUser { get; set; } = null!;
    public string Reason { get; set; } = string.Empty;
    // The reporter also blocked the sender (Conversation.IsBlocked) when reporting.
    public bool SenderBlocked { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedByUserId { get; set; }
}
