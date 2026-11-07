using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

public class Notification : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string UserId { get; set; } = string.Empty;
    public User User { get; set; } = null!;
    public NotificationType Type { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string? RelatedEntityType { get; set; }
    public string? RelatedEntityId { get; set; }
    public bool IsRead { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReadAt { get; set; }

    // Chat notifications are grouped per conversation: while one stays unread, new messages update this row
    // (latest preview / sender / avatar / time, UnreadCount++) instead of adding another.
    // RelatedEntityType "conversation" -> RelatedEntityId is the conversation id; "call" -> the call id.
    public CommunicationChannel? Channel { get; set; }
    // Storage key (not a URL: presigned links expire) of the sender's avatar; the DTO presigns it.
    public string? AvatarStorageKey { get; set; }
    // The newest message this notification stands for (deep link target).
    public string? MessageId { get; set; }
    public int UnreadCount { get; set; } = 1;
    // Null on rows created before grouping existed (read it as CreatedAt).
    public DateTime? UpdatedAt { get; set; }
}
