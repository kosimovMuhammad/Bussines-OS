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
    int Limit = 30,
    string? Folder = null,    // Instagram primary/general/requests: NOT available (422 channel_feature_not_supported), see handoff
    string? ContactId = null);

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
    bool IsBlocked,
    string? AssignedUserId,
    string? AssignedUserName,
    // WhatsApp only: end of the 24h customer-service window (last inbound + 24h). After it only approved
    // templates may be sent. Null for other channels, or when the customer never wrote.
    DateTime? WindowExpiresAt,
    DateTime CreatedAt,
    string? Folder = null,    // always null: Instagram folders are not exposed to our integration
    // false = read-only thread (a backfilled legacy conversation with no chat/recipient behind it): sending is refused with a coded 422
    // (conversation_read_only). ReadOnlyReason: no_telegram_chat | no_phone_number | no_instagram_recipient | no_email_address.
    bool CanSend = true,
    string? ReadOnlyReason = null);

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
    // Null when the file could not be fetched from the provider (too big / expired): show a placeholder.
    // For type Link this is the target link and fileName is its title.
    string? Url);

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
    DateTime? ReadAt,
    // Inline-keyboard buttons (Telegram): rows of { text, url?, callbackData? }.
    IReadOnlyList<IReadOnlyList<MessageButtonDto>>? Buttons = null,
    // Email: subject and the sanitized HTML body (render HTML when present, else content). Content is "subject\n\nplain text".
    string? Subject = null,
    string? HtmlBody = null);

public record MessageButtonDto(string Text, string? Url, string? CallbackData);

// Messages come oldest-first within the page. Pass NextBefore as ?before= to load the page of older ones (HasMore = there are older).
// With ?around=<messageId> the page is a window centred on that message; HasNewer/NextAfter then page forward via ?after=.
public record MessagePageDto(IReadOnlyList<MessageDto> Items, string? NextBefore, bool HasMore, string? NextAfter = null, bool HasNewer = false);

// One hit of GET /conversations/{id}/messages/search. JumpTo is the value for ?around= on the messages endpoint.
public record MessageSearchHitDto(string Id, string ConversationId, DateTime Timestamp, string Content, string Direction, string? SenderName, bool HasAttachments, string JumpTo);

// Newest hit first. Pass NextCursor as ?cursor= for the next (older) page.
public record MessageSearchPageDto(IReadOnlyList<MessageSearchHitDto> Items, string? NextCursor, bool HasMore);

// IsArchived: archive/unarchive. AssignedUserId: assign to a company user. ClearAssignee: true removes the assignee.
public record UpdateConversationRequest(bool? IsArchived = null, string? AssignedUserId = null, bool ClearAssignee = false, bool? IsBlocked = null);

// Deleting chats removes them and their messages from the CRM for every user; the customer's own app keeps them.
public record BulkDeleteConversationsRequest(IReadOnlyList<string> Ids);

public record BulkDeleteConversationsResult(int Deleted, IReadOnlyList<string> Failed);

public class BulkDeleteConversationsRequestValidator : FluentValidation.AbstractValidator<BulkDeleteConversationsRequest>
{
    public const int MaxIds = 100;

    public BulkDeleteConversationsRequestValidator()
    {
        RuleFor(x => x.Ids).NotNull().NotEmpty().Must(ids => ids.Count <= MaxIds).WithMessage($"At most {MaxIds} chats at a time");
        RuleForEach(x => x.Ids).NotEmpty();
    }
}

// MessageId: mark read up to this message; omitted = up to the newest message.
public record MarkConversationReadRequest(string? MessageId = null);

public record ConversationReadResultDto(string ConversationId, string? LastReadMessageId, int UnreadCount);

// Result of merging a duplicate thread into another: the surviving conversation and what was moved. The source is archived, not deleted.
public record ConversationMergeResultDto(ConversationDto Target, string ArchivedConversationId, int MovedMessages, int MovedReports, int MovedPendingAttachments, int MergedReadStates);

public record ChannelUnreadDto(string Channel, int UnreadCount, int UnreadConversations);

public record UnreadCountsDto(int Total, int TotalConversations, IReadOnlyList<ChannelUnreadDto> Channels);

public class UpdateConversationRequestValidator : AbstractValidator<UpdateConversationRequest>
{
    public UpdateConversationRequestValidator()
    {
        RuleFor(x => x).Must(x => x.IsArchived is not null || x.AssignedUserId is not null || x.ClearAssignee || x.IsBlocked is not null)
            .WithMessage("Nothing to update");
        RuleFor(x => x).Must(x => !(x.ClearAssignee && x.AssignedUserId is not null))
            .WithMessage("Cannot assign and clear the assignee at the same time");
    }
}

// ------------------------------------------------------------------ Part D: message actions

// POST /conversations/{id}/messages. Text is required unless AttachmentIds are given. TemplateId = a CRM message
// template (placeholders like {{firstName}} are filled from the contact) used as the text. Buttons = Telegram
// inline keyboard. WhatsAppTemplate is REQUIRED to message a customer outside WhatsApp's 24h window.
public record SendMessageRequest(
    string? Text = null,
    IReadOnlyList<string>? AttachmentIds = null,
    string? ReplyToMessageId = null,
    string? TemplateId = null,
    string? Subject = null,
    IReadOnlyList<IReadOnlyList<MessageButtonDto>>? Buttons = null,
    WhatsAppTemplateRef? WhatsAppTemplate = null,
    string? StickerId = null,   // a built-in sticker (GET /stickers/packs)
    string? GifUrl = null);     // a GIF picked from GET /gifs/search (use the item mp4Url); only the GIF provider CDN hosts are accepted

// Variables = BODY values in the order of GET /whatsapp/templates `variables`; HeaderVariables = TEXT header values;
// HeaderMediaUrl = public https URL for an IMAGE/VIDEO/DOCUMENT header. Omit all three for a template without variables.
public record WhatsAppTemplateRef(string Name, string LanguageCode, IReadOnlyList<string>? Variables = null, IReadOnlyList<string>? HeaderVariables = null, string? HeaderMediaUrl = null)
{
    public bool HasParameters => Variables is { Count: > 0 } || HeaderVariables is { Count: > 0 } || !string.IsNullOrWhiteSpace(HeaderMediaUrl);
}

// synced = the provider accepted the change; not_supported = this channel's API cannot do it (the CRM change
// still applied); failed = the provider call failed (Code says why, the CRM change still applied);
// skipped = nothing to sync (e.g. delete-for-me, message never reached the provider).
public record ProviderSyncDto(string Status, string? Code = null);

public record MessageActionResultDto(MessageDto Message, ProviderSyncDto ProviderSync);

public record EditMessageRequest(string Text);

public record ReactRequest(string Emoji);

public record ForwardMessageRequest(IReadOnlyList<string> TargetConversationIds);

public record BulkForwardRequest(IReadOnlyList<string> MessageIds, IReadOnlyList<string> TargetConversationIds);

public record ForwardFailureDto(string ConversationId, string MessageId, string Code, string Message);

public record ForwardResultDto(IReadOnlyList<MessageDto> Messages, IReadOnlyList<ForwardFailureDto> Failures);

public record ReportMessageRequest(string Reason, bool BlockSender = false);

public record MessageReportDto(
    string Id, string MessageId, string ConversationId, string ConversationName, string MessagePreview,
    string ReporterUserId, string ReporterName, string Reason, bool SenderBlocked, DateTime CreatedAt, DateTime? ResolvedAt);

public record QueryReportsRequest(bool? Resolved = null, int Limit = 50, int Offset = 0);

// Scope: "local" (delete for me) or "everyone".
public record BulkDeleteMessagesRequest(IReadOnlyList<string> Ids, string Scope);

public record BulkDeleteItemDto(string Id, bool Ok, string? Code, ProviderSyncDto? ProviderSync);

public record BulkDeleteResultDto(IReadOnlyList<BulkDeleteItemDto> Items);

public class SendMessageRequestValidator : AbstractValidator<SendMessageRequest>
{
    public SendMessageRequestValidator()
    {
        RuleFor(x => x).Must(x => !string.IsNullOrWhiteSpace(x.Text) || !string.IsNullOrWhiteSpace(x.TemplateId) || x.AttachmentIds is { Count: > 0 } || x.WhatsAppTemplate is not null || !string.IsNullOrWhiteSpace(x.StickerId) || !string.IsNullOrWhiteSpace(x.GifUrl))
            .WithMessage("Message is empty");
        RuleFor(x => x.Text).MaximumLength(10000);
        When(x => x.WhatsAppTemplate is not null, () =>
        {
            RuleFor(x => x.WhatsAppTemplate!.Name).NotEmpty().MaximumLength(512);
            RuleFor(x => x.WhatsAppTemplate!.LanguageCode).NotEmpty().MaximumLength(16);
            RuleFor(x => x.WhatsAppTemplate!.Variables).Must(v => v is null || (v.Count <= 30 && v.All(s => s.Length <= 1024))).WithMessage("Too many or too long template variables");
            RuleFor(x => x.WhatsAppTemplate!.HeaderVariables).Must(v => v is null || (v.Count <= 5 && v.All(s => s.Length <= 1024))).WithMessage("Too many or too long template header variables");
        });
    }
}

public class EditMessageRequestValidator : AbstractValidator<EditMessageRequest>
{
    public EditMessageRequestValidator() => RuleFor(x => x.Text).NotEmpty().MaximumLength(10000);
}

public class ReactRequestValidator : AbstractValidator<ReactRequest>
{
    public ReactRequestValidator() => RuleFor(x => x.Emoji).NotEmpty().MaximumLength(32);
}

public class ReportMessageRequestValidator : AbstractValidator<ReportMessageRequest>
{
    public ReportMessageRequestValidator() => RuleFor(x => x.Reason).NotEmpty().MaximumLength(1000);
}

// POST /conversations: start (or reopen) a thread with a contact on a channel that CRM users may open themselves
// (Sms, Whatsapp, Email, ManualNote). Telegram/Instagram only exist once the customer wrote first (422 customer_must_message_first).
public record OpenConversationRequest(string ContactId, CommunicationChannel Channel);

// Payload of the ConversationUpdated / ContactProfileUpdated events: the parts of a conversation-list row that are the
// same for every viewer (no per-user unreadCount - use UnreadCountsChanged / GET /conversations/unread-counts for that).
public record ConversationUpdateDto(
    string ConversationId,
    string Channel,
    string? ContactId,
    string DisplayName,
    string? Username,
    string? AvatarUrl,
    bool IsVerified,
    string? LastMessageId,
    string? LastMessagePreview,
    DateTime? LastMessageAt,
    string? LastMessageDirection,
    string? LastMessageStatus,
    bool IsArchived,
    bool IsBlocked,
    string? AssignedUserId);

// POST /conversations/{id}/link-contact
public record LinkConversationContactRequest(string ContactId);

// POST /conversations/{id}/create-contact: creates the contact, then links the conversation to it.
public record CreateConversationContactRequest(string FirstName, string? LastName = null, string? Phone = null, string? Email = null);

public record ConversationContactDto(ConversationDto Conversation, BusinessOS.Application.ViewModels.Contacts.ContactDto Contact);

public class LinkConversationContactRequestValidator : AbstractValidator<LinkConversationContactRequest>
{
    public LinkConversationContactRequestValidator() => RuleFor(x => x.ContactId).NotEmpty();
}

public class CreateConversationContactRequestValidator : AbstractValidator<CreateConversationContactRequest>
{
    public CreateConversationContactRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Email).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.Email));
    }
}
