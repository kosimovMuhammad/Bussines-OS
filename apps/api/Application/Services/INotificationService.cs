using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Notifications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Services;

public interface INotificationService
{
    Task<PagedResult<NotificationDto>> ListAsync(string userId, QueryNotificationsRequest query, CancellationToken cancellationToken = default);
    Task<NotificationDto> GetAsync(string userId, string id, CancellationToken cancellationToken = default);
    Task<int> GetUnreadCountAsync(string userId, CancellationToken cancellationToken = default);
    Task<NotificationDto> CreateAsync(string companyId, string actorUserId, CreateNotificationRequest request, CancellationToken cancellationToken = default);
    Task MarkReadAsync(string userId, string id, CancellationToken cancellationToken = default);
    Task MarkAllReadAsync(string userId, CancellationToken cancellationToken = default);
    Task DeleteAsync(string userId, string id, CancellationToken cancellationToken = default);

    // Entry point other services call to raise a notification. Gated by the recipient's
    // InApp preference for this Type - a disabled preference means no row is written at
    // all, not a written-but-suppressed one.
    Task NotifyAsync(string companyId, string userId, NotificationType type, string title, string body, string? relatedEntityType = null, string? relatedEntityId = null, CancellationToken cancellationToken = default);

    // An inbound customer message was saved (any channel): raises/updates ONE in-app notification per visible user and
    // conversation (grouped while unread) and pushes NotificationCreated/Updated + UnreadNotificationCountChanged over
    // SignalR. Needs message.ConversationId. Best effort: the message is already committed, so failures are logged.
    Task NotifyInboundMessageAsync(Communication message, CancellationToken cancellationToken = default);

    // The user opened/read the conversation: their unread notification for it becomes read (pushes the update).
    Task MarkConversationReadAsync(string companyId, string userId, string conversationId, CancellationToken cancellationToken = default);

    // Internal calls: ringing (IncomingCall) -> answered/declined (read) or unanswered (becomes MissedCall).
    Task NotifyIncomingCallAsync(string companyId, string calleeUserId, string callId, string callerName, string? callerAvatarUrl, bool video, CancellationToken cancellationToken = default);
    Task ResolveCallAsync(string companyId, string calleeUserId, string callId, CancellationToken cancellationToken = default);
    Task NotifyMissedCallAsync(string companyId, string calleeUserId, string callId, string callerName, string? callerAvatarUrl, bool video, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NotificationPreferenceDto>> GetPreferencesAsync(string userId, CancellationToken cancellationToken = default);
    Task UpdatePreferencesAsync(string companyId, string userId, UpdateNotificationPreferencesRequest request, CancellationToken cancellationToken = default);
}
