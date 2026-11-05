using FluentValidation;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.ViewModels.Communications;

// Filters for GET /conversations. Archived=false (default) hides archived threads, true shows ONLY archived.
// Linked: true = has a CRM contact, false = unlinked chats (Owner/Admin only), null = both.
// AssignedTo: a user id, or "me", or "none" (unassigned).
public record QueryConversationsRequest(
    CommunicationChannel? Channel = null,
    string? Search = null,
    string? AssignedTo = null,
    bool UnreadOnly = false,
    bool Archived = false,
    bool? Linked = null,
    string? Cursor = null,
    int Limit = 30);

public record ConversationDto(
    string Id,
    string Channel,
    string ChannelAccountId,
    string? ContactId,
    bool IsLinked,
    string DisplayName,
    string? Username,
    string? AvatarUrl,
    bool IsVerified,
    string? LastMessagePreview,
    DateTime? LastMessageAt,
    string? LastMessageDirection,
    string? LastMessageStatus,
    DateTime? LastInboundAt,
    int UnreadCount,
    bool IsArchived,
    string? AssignedUserId,
    string? AssignedUserName,
    // WhatsApp only: end of the 24h customer-service window (last inbound + 24h). After it only approved
    // templates may be sent. Null for other channels, or when the customer never wrote.
    DateTime? WindowExpiresAt,
    DateTime CreatedAt);

public record ConversationPageDto(IReadOnlyList<ConversationDto> Items, string? NextCursor, bool HasMore);

public record MessageAttachmentDto(
    string Id,
    string Type,
    string MimeType,
    long SizeBytes,
    string? FileName,
    int? DurationSec,
    string? Waveform,
    int? Width,
    int? Height,
    string Url);

public record MessageReactionDto(string Emoji, int Count, bool ReactedByMe, IReadOnlyList<string> UserIds);

public record ReplyPreviewDto(string Id, string? SenderName, string Direction, string Preview, bool IsDeleted, bool HasAttachment);

public record MessageDto(
    string Id,
    string ConversationId,
    string? ContactId,
    string Channel,
    string Direction,
    string Content,
    string Status,
    string? ErrorCode,
    DateTime Timestamp,
    string? SenderUserId,
    string? SenderName,
    string? SenderExternalId,
    ReplyPreviewDto? ReplyTo,
    string? ForwardedFromMessageId,
    IReadOnlyList<MessageReactionDto> Reactions,
    IReadOnlyList<MessageAttachmentDto> Attachments,
    bool IsEdited,
    DateTime? EditedAt,
    bool IsDeleted,
    DateTime? DeletedAt,
    bool IsPinned,
    DateTime? PinnedAt,
    DateTime? DeliveredAt,
    DateTime? ReadAt);

// Messages come oldest-first within the page. Pass NextBefore as ?before= to load the page of older ones.
public record MessagePageDto(IReadOnlyList<MessageDto> Items, string? NextBefore, bool HasMore);

// IsArchived: archive/unarchive. AssignedUserId: assign to a company user. ClearAssignee: true removes the assignee.
public record UpdateConversationRequest(bool? IsArchived = null, string? AssignedUserId = null, bool ClearAssignee = false);

// MessageId: mark read up to this message; omitted = up to the newest message.
public record MarkConversationReadRequest(string? MessageId = null);

public record ConversationReadResultDto(string ConversationId, string? LastReadMessageId, int UnreadCount);

public record ChannelUnreadDto(string Channel, int UnreadCount, int UnreadConversations);

public record UnreadCountsDto(int Total, int TotalConversations, IReadOnlyList<ChannelUnreadDto> Channels);

public class UpdateConversationRequestValidator : AbstractValidator<UpdateConversationRequest>
{
    public UpdateConversationRequestValidator()
    {
        RuleFor(x => x).Must(x => x.IsArchived is not null || x.AssignedUserId is not null || x.ClearAssignee)
            .WithMessage("Nothing to update");
        RuleFor(x => x).Must(x => !(x.ClearAssignee && x.AssignedUserId is not null))
            .WithMessage("Cannot assign and clear the assignee at the same time");
    }
}
