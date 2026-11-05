using BusinessOS.Application.ViewModels.Telegram;

namespace BusinessOS.Application.Abstraction;

public interface ITelegramApiClient
{
    Task<TelegramUser> GetMeAsync(string botToken, CancellationToken cancellationToken = default);

    Task<long?> SendMessageAsync(string botToken, long chatId, string text, CancellationToken cancellationToken = default);

    Task SendMessageWithContactRequestAsync(string botToken, long chatId, string text, string buttonText, CancellationToken cancellationToken = default);

    // Telegram echoes secretToken back on every webhook call as the "X-Telegram-Bot-Api-Secret-Token"
    // header - that's what lets TelegramWebhookController verify a call actually came from Telegram.
    Task SetWebhookAsync(string botToken, string webhookUrl, string secretToken, CancellationToken cancellationToken = default);

    // Send with optional reply target and inline keyboard (rows of buttons). Returns the Telegram message_id.
    Task<long?> SendMessageAsync(string botToken, long chatId, string text, long? replyToMessageId, IReadOnlyList<IReadOnlyList<TelegramButton>>? buttons, CancellationToken cancellationToken = default);

    // editMessageText (also used for captions via editMessageCaption when isCaption).
    Task EditMessageTextAsync(string botToken, long chatId, long messageId, string text, bool isCaption, CancellationToken cancellationToken = default);

    Task DeleteMessageAsync(string botToken, long chatId, long messageId, CancellationToken cancellationToken = default);

    // emoji == null removes the bot's reaction. A bot can hold at most one reaction per message.
    Task SetReactionAsync(string botToken, long chatId, long messageId, string? emoji, CancellationToken cancellationToken = default);

    Task PinMessageAsync(string botToken, long chatId, long messageId, bool pin, CancellationToken cancellationToken = default);

    Task AnswerCallbackQueryAsync(string botToken, string callbackQueryId, CancellationToken cancellationToken = default);

    // Upload a file (multipart). caption <= 1024 chars (ignored for stickers). Returns the new message_id.
    Task<long?> SendMediaAsync(string botToken, long chatId, TelegramMediaKind kind, byte[] content, string fileName, string mimeType, string? caption, long? replyToMessageId, int? durationSec, CancellationToken cancellationToken = default);

    // file_id of the largest size of the user's current profile photo, or null when they have none / hide it.
    Task<string?> GetProfilePhotoFileIdAsync(string botToken, long userId, CancellationToken cancellationToken = default);

    // getFile + download. Bot API limit is 20 MB; larger files are refused (returns null).
    Task<TelegramDownloadedFile?> DownloadFileAsync(string botToken, string fileId, long maxBytes, CancellationToken cancellationToken = default);
}
