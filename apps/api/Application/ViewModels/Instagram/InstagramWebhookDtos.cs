using System.Text.Json.Serialization;

namespace BusinessOS.Application.ViewModels.Instagram;

public record InstagramWebhookPayload(
    [property: JsonPropertyName("object")] string Object,
    [property: JsonPropertyName("entry")] List<InstagramWebhookEntry>? Entry);

public record InstagramWebhookEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("time")] long Time,
    [property: JsonPropertyName("messaging")] List<InstagramMessagingEvent>? Messaging);

public record InstagramMessagingEvent(
    [property: JsonPropertyName("sender")] InstagramSender Sender,
    [property: JsonPropertyName("recipient")] InstagramRecipient Recipient,
    [property: JsonPropertyName("timestamp")] long Timestamp,
    [property: JsonPropertyName("message")] InstagramMessage? Message,
    [property: JsonPropertyName("message_edit")] InstagramMessageEdit? MessageEdit = null,
    [property: JsonPropertyName("reaction")] InstagramReaction? Reaction = null);

// The recipient of an inbound message is our own Instagram Business Account - this is how we
// resolve which tenant (InstagramAccount.InstagramBusinessAccountId) a webhook call belongs to.
public record InstagramSender([property: JsonPropertyName("id")] string Id);

public record InstagramRecipient([property: JsonPropertyName("id")] string Id);

public record InstagramMessage(
    [property: JsonPropertyName("mid")] string Mid,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("is_echo")] bool? IsEcho = null,
    [property: JsonPropertyName("is_deleted")] bool? IsDeleted = null,
    [property: JsonPropertyName("attachments")] List<InstagramAttachment>? Attachments = null);

// type: image, video, audio, file, share, story_mention, reel, ig_reel, ... payload.url is a short-lived CDN link.
public record InstagramAttachment(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("payload")] InstagramAttachmentPayload? Payload);

public record InstagramAttachmentPayload(
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("title")] string? Title);

// The customer edited a message (webhook field message_edit).
public record InstagramMessageEdit(
    [property: JsonPropertyName("mid")] string Mid,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("num_edit")] int? NumEdit);

// The customer reacted / un-reacted (webhook field messaging_reactions): action is "react" or "unreact"; emoji is
// omitted on unreact.
public record InstagramReaction(
    [property: JsonPropertyName("mid")] string Mid,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("emoji")] string? Emoji,
    [property: JsonPropertyName("reaction")] string? Reaction);
