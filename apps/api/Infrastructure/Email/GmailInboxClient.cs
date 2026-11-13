using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Email;

// Gmail API (scopes gmail.readonly / gmail.modify are already requested at connect time).
//   first sync : users/me/profile (historyId, taken BEFORE listing so nothing is missed) + messages.list q="in:inbox newer_than:7d"
//   later      : users/me/history?startHistoryId&historyTypes=messageAdded&labelId=INBOX; a 404 (history expired, ~1 week) falls back to a first sync
//   per message: messages.get?format=full (+ attachments.get for each attachment); mail we sent (SENT/DRAFT labels) is skipped.
public class GmailInboxClient(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<GmailInboxClient> logger) : IEmailInboxClient
{
    private const string Base = "https://gmail.googleapis.com/gmail/v1/users/me";
    private const long MaxAttachmentBytes = 25L * 1024 * 1024;

    public OAuthProvider Provider => OAuthProvider.Google;

    public async Task<EmailSyncPage> SyncAsync(string accessToken, string? cursor, int maxMessages, CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        string nextCursor;

        if (cursor is not null)
        {
            var (status, history) = await GetAsync($"{Base}/history?startHistoryId={Uri.EscapeDataString(cursor)}&historyTypes=messageAdded&labelId=INBOX&maxResults=100", accessToken, allow404: true, cancellationToken);
            if (status == 404)
            {
                cursor = null; // history expired -> start over
            }
            else
            {
                nextCursor = history.TryGetProperty("historyId", out var h) ? h.ToString() : cursor;
                if (history.TryGetProperty("history", out var entries))
                {
                    foreach (var entry in entries.EnumerateArray())
                    {
                        if (entry.TryGetProperty("messagesAdded", out var added))
                        {
                            ids.AddRange(added.EnumerateArray().Select(a => a.GetProperty("message").GetProperty("id").GetString()!));
                        }
                    }
                }

                return await LoadAsync(accessToken, ids.Distinct().Take(maxMessages).ToList(), nextCursor, cancellationToken);
            }
        }

        var (_, profile) = await GetAsync($"{Base}/profile", accessToken, allow404: false, cancellationToken);
        nextCursor = profile.GetProperty("historyId").ToString();
        var (_, list) = await GetAsync($"{Base}/messages?q={Uri.EscapeDataString("in:inbox newer_than:7d")}&maxResults={Math.Clamp(maxMessages, 1, 100)}", accessToken, allow404: false, cancellationToken);
        if (list.TryGetProperty("messages", out var messages))
        {
            ids.AddRange(messages.EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
        }

        ids.Reverse(); // oldest first
        return await LoadAsync(accessToken, ids.Take(maxMessages).ToList(), nextCursor, cancellationToken);
    }

    private async Task<EmailSyncPage> LoadAsync(string accessToken, List<string> ids, string nextCursor, CancellationToken cancellationToken)
    {
        var result = new List<InboundEmail>();
        foreach (var id in ids)
        {
            var (status, message) = await GetAsync($"{Base}/messages/{Uri.EscapeDataString(id)}?format=full", accessToken, allow404: true, cancellationToken);
            if (status == 404)
            {
                continue; // deleted between history and fetch
            }

            var parsed = await ParseAsync(message, (messageId, attachmentId) => FetchAttachmentAsync(accessToken, messageId, attachmentId, cancellationToken));
            if (parsed is not null)
            {
                result.Add(parsed);
            }
        }

        return new EmailSyncPage(result, nextCursor);
    }

    private async Task<byte[]> FetchAttachmentAsync(string accessToken, string messageId, string attachmentId, CancellationToken cancellationToken)
    {
        var (_, body) = await GetAsync($"{Base}/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(attachmentId)}", accessToken, allow404: false, cancellationToken);
        return DecodeBase64Url(body.GetProperty("data").GetString() ?? string.Empty);
    }

    // Pure parsing of a messages.get (format=full) resource - public so it can be tested with sample payloads.
    public static async Task<InboundEmail?> ParseAsync(JsonElement message, Func<string, string, Task<byte[]>> fetchAttachment)
    {
        if (message.TryGetProperty("labelIds", out var labels) && labels.EnumerateArray().Any(l => l.GetString() is "SENT" or "DRAFT"))
        {
            return null;
        }

        var id = message.GetProperty("id").GetString()!;
        var payload = message.GetProperty("payload");
        string? Header(string name) => payload.TryGetProperty("headers", out var headers)
            ? headers.EnumerateArray().FirstOrDefault(h => string.Equals(h.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } h
                ? h.GetProperty("value").GetString()
                : null
            : null;

        var (fromName, fromEmail) = EmailAddressParser.Parse(Header("From"));
        if (string.IsNullOrEmpty(fromEmail))
        {
            return null;
        }

        string? text = null, html = null;
        var attachments = new List<InboundEmailAttachment>();
        await WalkAsync(payload, id, fetchAttachment, part =>
        {
            var mime = part.TryGetProperty("mimeType", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            var body = part.TryGetProperty("body", out var b) ? b : default;
            var data = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("data", out var d) ? d.GetString() : null;
            var fileName = part.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
            if (string.IsNullOrEmpty(fileName) && data is not null)
            {
                if (mime == "text/plain") text ??= Encoding.UTF8.GetString(DecodeBase64Url(data));
                else if (mime == "text/html") html ??= Encoding.UTF8.GetString(DecodeBase64Url(data));
            }
        }, attachments);

        var received = message.TryGetProperty("internalDate", out var internalDate) && long.TryParse(internalDate.GetString(), out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            : DateTime.UtcNow;

        return new InboundEmail(
            id, Header("Message-ID")?.Trim(), Header("In-Reply-To")?.Trim(), SplitReferences(Header("References")),
            fromEmail, fromName, Header("Subject") ?? string.Empty, text, html, received, attachments);
    }

    private static async Task WalkAsync(JsonElement part, string messageId, Func<string, string, Task<byte[]>> fetchAttachment, Action<JsonElement> visit, List<InboundEmailAttachment> attachments)
    {
        visit(part);
        var fileName = part.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
        var body = part.TryGetProperty("body", out var b) ? b : default;
        if (!string.IsNullOrEmpty(fileName) && body.ValueKind == JsonValueKind.Object)
        {
            var size = body.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
            if (size <= MaxAttachmentBytes)
            {
                byte[]? bytes = null;
                if (body.TryGetProperty("attachmentId", out var attachmentId) && attachmentId.GetString() is { Length: > 0 } aid)
                {
                    bytes = await fetchAttachment(messageId, aid);
                }
                else if (body.TryGetProperty("data", out var inline) && inline.GetString() is { } inlineData)
                {
                    bytes = DecodeBase64Url(inlineData);
                }

                if (bytes is not null)
                {
                    var mime = part.TryGetProperty("mimeType", out var m) ? m.GetString() ?? "application/octet-stream" : "application/octet-stream";
                    var disposition = part.TryGetProperty("headers", out var headers)
                        ? headers.EnumerateArray().FirstOrDefault(h => string.Equals(h.GetProperty("name").GetString(), "Content-Disposition", StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } h ? h.GetProperty("value").GetString() : null
                        : null;
                    attachments.Add(new InboundEmailAttachment(fileName, mime, bytes, disposition?.StartsWith("inline", StringComparison.OrdinalIgnoreCase) == true));
                }
            }
        }

        if (part.TryGetProperty("parts", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                await WalkAsync(child, messageId, fetchAttachment, visit, attachments);
            }
        }
    }

    public async Task<OAuthTokenResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = configuration["GOOGLE_CLIENT_ID"] ?? string.Empty,
                ["client_secret"] = configuration["GOOGLE_CLIENT_SECRET"] ?? string.Empty,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
            }), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException("Google token endpoint is unreachable") { IsTimeout = true };
        }

        if (!response.IsSuccessStatusCode)
        {
            // Google's error/error_description carry no secrets (e.g. invalid_grant "Token has been expired or revoked",
            // which is also what a "Testing" OAuth app does to every refresh token after 7 days).
            var reason = await response.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("Google refused to refresh a Gmail token: status={Status} body={Body}",
                (int)response.StatusCode, reason.Length > 300 ? reason[..300] : reason);

            // invalid_grant = the user revoked access: surface as 401 so the account shows "reconnect".
            throw new ExternalServiceException("Google rejected the refresh token") { ProviderStatusCode = response.StatusCode == System.Net.HttpStatusCode.BadRequest ? 401 : (int)response.StatusCode };
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var access = doc.RootElement.GetProperty("access_token").GetString()!;
        var expires = doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
        return new OAuthTokenResult(access, doc.RootElement.TryGetProperty("refresh_token", out var r) ? r.GetString() : null, DateTime.UtcNow.AddSeconds(expires));
    }

    private async Task<(int Status, JsonElement Body)> GetAsync(string url, string accessToken, bool allow404, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage response;
        string body;
        try
        {
            response = await client.GetAsync(url, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Gmail API read failed to complete");
            throw new ExternalServiceException("Gmail API request timed out or is unreachable") { IsTimeout = true };
        }

        if (allow404 && response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return (404, default);
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Gmail API rejected a read: status={Status}", (int)response.StatusCode);
            throw new ExternalServiceException($"Gmail API request failed ({(int)response.StatusCode})")
            {
                ProviderStatusCode = (int)response.StatusCode,
                RetryAfterSeconds = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalSeconds : null,
            };
        }

        return ((int)response.StatusCode, JsonDocument.Parse(body).RootElement.Clone());
    }

    internal static byte[] DecodeBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    internal static IReadOnlyList<string> SplitReferences(string? header) =>
        string.IsNullOrWhiteSpace(header) ? [] : header.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
}

// "Name <a@b.c>", "<a@b.c>", "a@b.c" -> (name, address lower-cased).
public static class EmailAddressParser
{
    public static (string? Name, string? Email) Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return (null, null);
        }

        try
        {
            var address = new System.Net.Mail.MailAddress(header.Trim());
            return (string.IsNullOrWhiteSpace(address.DisplayName) ? null : address.DisplayName.Trim(), address.Address.ToLowerInvariant());
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }
}
