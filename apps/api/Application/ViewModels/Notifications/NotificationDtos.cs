using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Notifications;

// Chat notifications are one row per conversation (while unread): Title = sender display name, Body = latest message
// preview ("Missed call" for calls), Count = how many messages it stands for, MessageId = the newest one.
// RelatedEntityType is "conversation" (RelatedEntityId = conversation id) or "call" (= call id); rows created by
// other triggers keep their old values. DeepLink is a ready frontend path, null when the row has no target.
public record NotificationDto(
    string Id,
    string Type,
    string Title,
    string Body,
    string? RelatedEntityType,
    string? RelatedEntityId,
    bool IsRead,
    DateTime CreatedAt,
    DateTime? ReadAt,
    string? Channel,
    string? AvatarUrl,
    DateTime UpdatedAt,
    int Count,
    string? MessageId,
    string? DeepLink);

// Payload of the UnreadNotificationCountChanged event: unread notification rows (one per chat), not messages.
public record UnreadNotificationCountDto(int UnreadCount);

public record QueryNotificationsRequest(bool? IsRead = null, int Page = 1, int Limit = 20);

// Explicit admin action, not a system trigger - always written regardless of the target
// user's InApp preference (preferences only govern automated NotifyAsync triggers).
public record CreateNotificationRequest(string TargetUserId, NotificationType Type, string Title, string Body, string? RelatedEntityType = null, string? RelatedEntityId = null);

public class CreateNotificationRequestValidator : AbstractValidator<CreateNotificationRequest>
{
    public CreateNotificationRequestValidator()
    {
        RuleFor(x => x.TargetUserId).NotEmpty();
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Body).NotEmpty().MaximumLength(2000);
    }
}

public record NotificationPreferenceDto(string Type, string Channel, bool Enabled);

public record NotificationPreferenceItem(NotificationType Type, NotificationChannel Channel, bool Enabled);

public record UpdateNotificationPreferencesRequest(IReadOnlyList<NotificationPreferenceItem> Preferences);

public class UpdateNotificationPreferencesRequestValidator : AbstractValidator<UpdateNotificationPreferencesRequest>
{
    public UpdateNotificationPreferencesRequestValidator()
    {
        RuleFor(x => x.Preferences).NotNull();
        RuleForEach(x => x.Preferences).ChildRules(item =>
        {
            item.RuleFor(i => i.Type).IsInEnum();
            item.RuleFor(i => i.Channel).IsInEnum();
        });
    }
}
