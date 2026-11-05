using System.Text.Json.Serialization;

namespace BusinessOS.Application.ViewModels.Telegram;

public record TelegramUpdate(
    [property: JsonPropertyName("update_id")] long UpdateId,
    [property: JsonPropertyName("message")] TelegramMessage? Message,
    [property: JsonPropertyName("edited_message")] TelegramMessage? EditedMessage = null,
    [property: JsonPropertyName("callback_query")] TelegramCallbackQuery? CallbackQuery = null,
    [property: JsonPropertyName("message_reaction")] TelegramMessageReaction? MessageReaction = null);

public record TelegramMessage(
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("date")] long Date,
    [property: JsonPropertyName("chat")] TelegramChat Chat,
    [property: JsonPropertyName("from")] TelegramUser? From,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("contact")] TelegramContact? Contact,
    [property: JsonPropertyName("caption")] string? Caption = null,
    [property: JsonPropertyName("edit_date")] long? EditDate = null);

public record TelegramChat(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("type")] string Type);

// Also used as the response shape of the Bot API's getMe method.
public record TelegramUser(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("is_bot")] bool IsBot,
    [property: JsonPropertyName("first_name")] string? FirstName,
    [property: JsonPropertyName("last_name")] string? LastName,
    [property: JsonPropertyName("username")] string? Username);

public record TelegramContact(
    [property: JsonPropertyName("phone_number")] string PhoneNumber,
    [property: JsonPropertyName("first_name")] string? FirstName,
    [property: JsonPropertyName("last_name")] string? LastName,
    [property: JsonPropertyName("user_id")] long? UserId);

public record TelegramDownloadedFile(byte[] Content, string MimeType, string? FileName);

// One inline-keyboard button: either a link (Url) or a callback (CallbackData, 1-64 bytes).
public record TelegramButton(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("url")] string? Url = null,
    [property: JsonPropertyName("callback_data")] string? CallbackData = null);

// A press on an inline-keyboard button of one of our bot's messages.
public record TelegramCallbackQuery(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("from")] TelegramUser From,
    [property: JsonPropertyName("message")] TelegramMessage? Message,
    [property: JsonPropertyName("data")] string? Data);

// A customer reacted to / un-reacted from a message. Telegram only delivers this when "message_reaction" is in
// allowed_updates (we set it in setWebhook) and never for reactions set by bots.
public record TelegramMessageReaction(
    [property: JsonPropertyName("chat")] TelegramChat Chat,
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("user")] TelegramUser? User,
    [property: JsonPropertyName("date")] long Date,
    [property: JsonPropertyName("new_reaction")] List<TelegramReactionType>? NewReaction);

public record TelegramReactionType(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("emoji")] string? Emoji);

// How a file is sent through the Bot API (maps to sendPhoto / sendVideo / sendDocument / sendVoice / sendAudio / sendSticker).
public enum TelegramMediaKind
{
    Photo,
    Video,
    Document,
    Voice,
    Audio,
    Sticker,
}
