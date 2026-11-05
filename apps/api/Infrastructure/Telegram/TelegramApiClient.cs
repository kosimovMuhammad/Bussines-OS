using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Telegram;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Telegram;

public class TelegramApiClient(IHttpClientFactory httpClientFactory, ILogger<TelegramApiClient> logger) : ITelegramApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<TelegramUser> GetMeAsync(string botToken, CancellationToken cancellationToken = default) =>
        await SendAsync<TelegramUser>(botToken, "getMe", new { }, cancellationToken)
        ?? throw new ExternalServiceException("Telegram API returned an empty getMe result");

    public async Task<long?> SendMessageAsync(string botToken, long chatId, string text, CancellationToken cancellationToken = default)
    {
        var sent = await SendAsync<TelegramMessage>(botToken, "sendMessage", new { chat_id = chatId, text }, cancellationToken);
        return sent?.MessageId;
    }

    public Task SendMessageWithContactRequestAsync(string botToken, long chatId, string text, string buttonText, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(botToken, "sendMessage", new
        {
            chat_id = chatId,
            text,
            reply_markup = new
            {
                keyboard = new[] { new[] { new { text = buttonText, request_contact = true } } },
                resize_keyboard = true,
                one_time_keyboard = true,
            },
        }, cancellationToken);

    public Task SetWebhookAsync(string botToken, string webhookUrl, string secretToken, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(botToken, "setWebhook", new
        {
            url = webhookUrl,
            secret_token = secretToken,
            // message_reaction is NOT in Telegram's default allowed_updates; edits and button presses are listed explicitly too.
            allowed_updates = new[] { "message", "edited_message", "callback_query", "message_reaction" },
        }, cancellationToken);

    public async Task<long?> SendMessageAsync(string botToken, long chatId, string text, long? replyToMessageId, IReadOnlyList<IReadOnlyList<TelegramButton>>? buttons, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?> { ["chat_id"] = chatId, ["text"] = text };
        if (replyToMessageId is { } reply)
        {
            payload["reply_parameters"] = new { message_id = reply, allow_sending_without_reply = true };
        }

        if (buttons is { Count: > 0 })
        {
            payload["reply_markup"] = new { inline_keyboard = buttons };
        }

        var sent = await SendAsync<TelegramMessage>(botToken, "sendMessage", payload, cancellationToken);
        return sent?.MessageId;
    }

    public Task EditMessageTextAsync(string botToken, long chatId, long messageId, string text, bool isCaption, CancellationToken cancellationToken = default) =>
        isCaption
            ? SendAsync<JsonElement>(botToken, "editMessageCaption", new { chat_id = chatId, message_id = messageId, caption = text }, cancellationToken)
            : SendAsync<JsonElement>(botToken, "editMessageText", new { chat_id = chatId, message_id = messageId, text }, cancellationToken);

    public Task DeleteMessageAsync(string botToken, long chatId, long messageId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(botToken, "deleteMessage", new { chat_id = chatId, message_id = messageId }, cancellationToken);

    public Task SetReactionAsync(string botToken, long chatId, long messageId, string? emoji, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(botToken, "setMessageReaction", new
        {
            chat_id = chatId,
            message_id = messageId,
            reaction = emoji is null ? Array.Empty<object>() : new object[] { new { type = "emoji", emoji } },
        }, cancellationToken);

    public Task PinMessageAsync(string botToken, long chatId, long messageId, bool pin, CancellationToken cancellationToken = default) =>
        pin
            ? SendAsync<JsonElement>(botToken, "pinChatMessage", new { chat_id = chatId, message_id = messageId, disable_notification = true }, cancellationToken)
            : SendAsync<JsonElement>(botToken, "unpinChatMessage", new { chat_id = chatId, message_id = messageId }, cancellationToken);

    public Task AnswerCallbackQueryAsync(string botToken, string callbackQueryId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(botToken, "answerCallbackQuery", new { callback_query_id = callbackQueryId }, cancellationToken);

    public async Task<long?> SendMediaAsync(string botToken, long chatId, TelegramMediaKind kind, byte[] content, string fileName, string mimeType, string? caption, long? replyToMessageId, int? durationSec, CancellationToken cancellationToken = default)
    {
        var (method, field) = kind switch
        {
            TelegramMediaKind.Photo => ("sendPhoto", "photo"),
            TelegramMediaKind.Video => ("sendVideo", "video"),
            TelegramMediaKind.Voice => ("sendVoice", "voice"),
            TelegramMediaKind.Audio => ("sendAudio", "audio"),
            TelegramMediaKind.Sticker => ("sendSticker", "sticker"),
            _ => ("sendDocument", "document"),
        };

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString(System.Globalization.CultureInfo.InvariantCulture)), "chat_id");
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mimeType, out var parsed) ? parsed : new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, field, fileName);
        if (!string.IsNullOrEmpty(caption) && kind != TelegramMediaKind.Sticker)
        {
            form.Add(new StringContent(caption), "caption");
        }

        if (replyToMessageId is { } reply)
        {
            form.Add(new StringContent(JsonSerializer.Serialize(new { message_id = reply, allow_sending_without_reply = true })), "reply_parameters");
        }

        if (durationSec is { } seconds && kind is TelegramMediaKind.Voice or TelegramMediaKind.Audio or TelegramMediaKind.Video)
        {
            form.Add(new StringContent(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)), "duration");
        }

        var sent = await SendAsync<TelegramMessage>(botToken, method, new { }, cancellationToken, form);
        return sent?.MessageId;
    }

    public async Task<string?> GetProfilePhotoFileIdAsync(string botToken, long userId, CancellationToken cancellationToken = default)
    {
        var photos = await SendAsync<TelegramUserProfilePhotos>(botToken, "getUserProfilePhotos", new { user_id = userId, limit = 1 }, cancellationToken);
        // photos[0] = the newest photo in up to 4 sizes, smallest first.
        return photos?.Photos is { Count: > 0 } sets && sets[0].Count > 0 ? sets[0][^1].FileId : null;
    }

    public async Task<TelegramDownloadedFile?> DownloadFileAsync(string botToken, string fileId, long maxBytes, CancellationToken cancellationToken = default)
    {
        var file = await SendAsync<TelegramFileInfo>(botToken, "getFile", new { file_id = fileId }, cancellationToken);
        if (file?.FilePath is not { Length: > 0 } path || file.FileSize > maxBytes)
        {
            return null;
        }

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        try
        {
            // The bot token is part of the URL by Telegram's design - it is never logged.
            using var response = await client.GetAsync($"https://api.telegram.org/file/bot{botToken}/{path}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException("Telegram file download failed") { ProviderStatusCode = (int)response.StatusCode };
            }

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return bytes.LongLength > maxBytes ? null : new TelegramDownloadedFile(bytes, MimeFromPath(path), Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Telegram file download failed to complete");
            throw new ExternalServiceException("Telegram file download timed out or is unreachable") { IsTimeout = true };
        }
    }

    private static string MimeFromPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".mp4" => "video/mp4",
        ".ogg" or ".oga" => "audio/ogg",
        ".mp3" => "audio/mpeg",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    // Single place that actually calls the Bot API - every method funnels through here so
    // there is exactly one HTTP-call/error-parsing implementation (same reasoning as
    // MetaWhatsAppClient.SendAsync).
    private async Task<T?> SendAsync<T>(string botToken, string method, object payload, CancellationToken cancellationToken, HttpContent? content = null)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(content is null ? 10 : 90);

        HttpResponseMessage response;
        string body;
        try
        {
            response = content is null
                ? await client.PostAsJsonAsync($"https://api.telegram.org/bot{botToken}/{method}", payload, cancellationToken)
                : await client.PostAsync($"https://api.telegram.org/bot{botToken}/{method}", content, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        // Distinguish "our own timeout/network failure" from the caller actually cancelling
        // the request - only the former should degrade to a 502 instead of propagating as
        // cancellation (mirrors the Redis-unreachable fallback pattern).
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Telegram API request '{Method}' failed to complete", method);
            throw new ExternalServiceException($"Telegram API request '{method}' timed out or is unreachable") { IsTimeout = true };
        }

        TelegramApiResponse<T>? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<TelegramApiResponse<T>>(body, JsonOptions);
        }
        catch (JsonException)
        {
            envelope = null;
        }

        if (envelope is null || !envelope.Ok)
        {
            // Never log botToken - it's embedded in the request URL, not the response body.
            logger.LogWarning(
                "Telegram API rejected {Method}: status={StatusCode} description={Description}",
                method, (int)response.StatusCode, envelope?.Description);

            throw new ExternalServiceException(envelope?.Description ?? $"Telegram API request '{method}' failed: {response.StatusCode}")
            {
                ProviderStatusCode = envelope?.ErrorCode ?? (int)response.StatusCode,
                RetryAfterSeconds = envelope?.Parameters?.RetryAfter ?? (response.Headers.RetryAfter?.Delta is { } delta ? (int)delta.TotalSeconds : null),
            };
        }

        return envelope.Result;
    }

    private class TelegramUserProfilePhotos
    {
        [JsonPropertyName("photos")]
        public List<List<TelegramPhotoSizeItem>>? Photos { get; set; }
    }

    private class TelegramPhotoSizeItem
    {
        [JsonPropertyName("file_id")]
        public string FileId { get; set; } = string.Empty;
    }

    private class TelegramFileInfo
    {
        [JsonPropertyName("file_path")]
        public string? FilePath { get; set; }

        [JsonPropertyName("file_size")]
        public long? FileSize { get; set; }
    }

    private class TelegramApiResponse<T>
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("result")]
        public T? Result { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("error_code")]
        public int? ErrorCode { get; set; }

        [JsonPropertyName("parameters")]
        public TelegramResponseParameters? Parameters { get; set; }
    }

    private class TelegramResponseParameters
    {
        [JsonPropertyName("retry_after")]
        public int? RetryAfter { get; set; }
    }
}
