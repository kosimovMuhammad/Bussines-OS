using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// One thread with one external party on one connected channel account. Messages stay in the
// communications table (Communication.ConversationId).
//
// Visibility: with a Contact, normal contact-branch scoping applies. WITHOUT a Contact (an
// unlinked Telegram/Instagram chat) the conversation is company-level and visible only to
// Owner and Admin until it is linked (see DataContext.ApplyConversationFilter).
public class Conversation : IContactBranchScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string? ContactId { get; set; }
    public Contact? Contact { get; set; }

    public CommunicationChannel Channel { get; set; }

    // Id of the connected account that carries this thread: TelegramAccount / WhatsAppAccount /
    // InstagramAccount id, the sender's OAuthConnection id for email, or "manual" for notes and
    // calls. Never null so the unique index below actually enforces uniqueness.
    public string ChannelAccountId { get; set; } = string.Empty;

    // Telegram chat id / Instagram IGSID / WhatsApp normalized phone / email address or thread id.
    public string ExternalThreadId { get; set; } = string.Empty;

    // Denormalized pointers for the conversation list. LastMessageId is deliberately not an FK.
    public string? LastMessageId { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public string? LastMessagePreview { get; set; }

    public string? AssignedUserId { get; set; }
    public User? AssignedUser { get; set; }

    // The other party's public profile on this channel (fetched from the provider by ProfileRefreshJob).
    // Lives on the thread, not the contact: one contact can have an Instagram AND a Telegram thread with
    // different names/avatars. Avatars are copied into our own storage (provider URLs expire).
    public string? ExternalDisplayName { get; set; }
    public string? ExternalUsername { get; set; }
    public string? AvatarStorageKey { get; set; }
    public bool IsVerified { get; set; }
    public DateTime? ProfileFetchedAt { get; set; }
    // Retry bookkeeping for the profile job: consecutive failures and the earliest next attempt.
    public int ProfileFetchAttempts { get; set; }
    public DateTime? ProfileNextAttemptAt { get; set; }

    // Blocked by a CRM user (via a message report): sending is refused until unblocked.
    public bool IsBlocked { get; set; }
    public DateTime? BlockedAt { get; set; }
    public string? BlockedByUserId { get; set; }

    public bool IsArchived { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<Communication> Messages { get; set; } = new List<Communication>();
}
