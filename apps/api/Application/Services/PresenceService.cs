using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Presence of a CRM user: online = has at least one open SignalR connection (any tab/device); lastSeenAt = when the last
// connection closed (persisted in User.LastSeenAt so it survives restarts). Null while online and for never-seen users.
public record UserPresenceDto(string UserId, string Name, bool IsOnline, DateTime? LastSeenAt);

// Presence of the OTHER party of a conversation. None of Telegram bots, Instagram, WhatsApp Cloud API, SMS or email expose
// customer presence, so Supported is false, IsOnline is false and LastSeenAt is null: the UI should show the channel name.
// LastActivityAt (the customer's last inbound message) is real data and may be shown as "last wrote ...".
public record ConversationPresenceDto(string ConversationId, string Channel, bool Supported, bool IsOnline, DateTime? LastSeenAt, DateTime? LastActivityAt);

// Payload of the PresenceChanged hub event (sent to everyone in the company).
public record PresenceChangedEvent(string UserId, bool IsOnline, DateTime? LastSeenAt);

public interface IPresenceService
{
    Task<IReadOnlyList<UserPresenceDto>> ListUsersAsync(string companyId, CancellationToken cancellationToken = default);
    Task<UserPresenceDto> GetUserAsync(string companyId, string userId, CancellationToken cancellationToken = default);
    Task<ConversationPresenceDto> GetConversationAsync(string companyId, string conversationId, CancellationToken cancellationToken = default);
    // Called by the hub when the user's last connection closes. Returns the stored timestamp.
    Task<DateTime> MarkSeenAsync(string companyId, string userId, CancellationToken cancellationToken = default);
}

public class PresenceService(IAppDbContext db, IPresenceTracker tracker) : IPresenceService
{
    public async Task<IReadOnlyList<UserPresenceDto>> ListUsersAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var online = tracker.OnlineUserIds(companyId);
        var users = await db.Users.Where(u => u.CompanyId == companyId && u.Status == UserStatus.Active)
            .OrderBy(u => u.Name).Select(u => new { u.Id, u.Name, u.LastSeenAt }).ToListAsync(cancellationToken);
        return users.Select(u => Map(u.Id, u.Name, u.LastSeenAt, online.Contains(u.Id))).ToList();
    }

    public async Task<UserPresenceDto> GetUserAsync(string companyId, string userId, CancellationToken cancellationToken = default)
    {
        var u = await db.Users.Where(x => x.CompanyId == companyId && x.Id == userId).Select(x => new { x.Id, x.Name, x.LastSeenAt }).FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("User not found");
        return Map(u.Id, u.Name, u.LastSeenAt, tracker.IsOnline(companyId, userId));
    }

    public async Task<ConversationPresenceDto> GetConversationAsync(string companyId, string conversationId, CancellationToken cancellationToken = default)
    {
        // db.Conversations carries the visibility filter: a conversation the caller may not see is a 404.
        var conversation = await db.Conversations.Where(c => c.Id == conversationId && c.CompanyId == companyId).Select(c => new { c.Id, c.Channel }).FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Conversation not found");
        var lastInbound = await db.Communications
            .Where(m => m.CompanyId == companyId && m.ConversationId == conversationId && m.Direction == CommunicationDirection.Inbound && m.DeletedAt == null)
            .MaxAsync(m => (DateTime?)m.Timestamp, cancellationToken);
        return new ConversationPresenceDto(conversation.Id, conversation.Channel.ToString(), false, false, null, lastInbound);
    }

    public async Task<DateTime> MarkSeenAsync(string companyId, string userId, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId && u.CompanyId == companyId, cancellationToken);
        if (user is not null)
        {
            user.LastSeenAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        return now;
    }

    private static UserPresenceDto Map(string id, string name, DateTime? lastSeenAt, bool online) =>
        new(id, name, online, online ? null : lastSeenAt);
}
