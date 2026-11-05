using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Email;

// Microsoft Graph (scope Mail.Read is already requested at connect time). Polling the inbox folder ordered by
// receivedDateTime: cursor = the receivedDateTime of the newest message seen (first sync: the last 7 days). The filter is
// "ge", so the boundary message comes again and is dropped by the dedupe on ProviderMessageId. RFC headers (In-Reply-To /
// References) come from internetMessageHeaders; file attachments are base64 in /messages/{id}/attachments.
public class OutlookInboxClient(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<OutlookInboxClient> logger) : IEmailInboxClient
{
    private const string Graph = "https://graph.microsoft.com/v1.0/me";
    private const long MaxAttachmentBytes = 25L * 1024 * 1024;
    private const string Select = "id,internetMessageId,subject,from,receivedDateTime,body,hasAttachments,isDraft,internetMessageHeaders";

    public OAuthProvider Provider => OAuthProvider.Microsoft;

    public async Task<EmailSyncPage> SyncAsync(string accessToken, string? cursor, int maxMessages, CancellationToken cancellationToken = default)
    {
        var since = cursor is not null && DateTime.TryParse(cursor, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTime.UtcNow.AddDays(-7);
        var filter = $"receivedDateTime ge {since:yyyy-MM-ddTHH:mm:ss.fffZ}";
        var url = $"{Graph}/mailFolders/inbox/messages?$filter={Uri.EscapeDataString(filter)}&$orderby={Uri.EscapeDataString("receivedDateTime asc")}&$top={Math.Clamp(maxMessages, 1, 50)}&$select={Select}";

        var page = await GetAsync(url, accessToken, cancellationToken);
        var messages = new List<InboundEmail>();
        var newest = since;
        foreach (var item in page.GetProperty("value").EnumerateArray())
        {
            if (item.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var received = item.TryGetProperty("receivedDateTime", out var r) && DateTime.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var rd) ? rd : DateTime.UtcNow;
            if (received > newest)
            {
                newest = received;
            }

            var hasAttachments = item.TryGetProperty("hasAttachments", out var ha) && ha.ValueKind == JsonValueKind.True;
            var attachments = hasAttachments ? await LoadAttachmentsAsync(accessToken, item.GetProperty("id").GetString()!, cancellationToken) : [];
            var parsedMail = Parse(item, attachments);
            if (parsedMail is not null)
            {
                messages.Add(parsedMail);
            }
        }

        return new EmailSyncPage(messages, newest.ToString("o", CultureInfo.InvariantCulture));
    }

    // Pure parsing of one Graph message resource - public so it can be tested with sample payloads.
    public static InboundEmail? Parse(JsonElement item, IReadOnlyList<InboundEmailAttachment> attachments)
    {
        JsonElement ea = default;
        var hasFrom = item.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Object && f.TryGetProperty("emailAddress", out ea);
        var email = hasFrom && ea.TryGetProperty("address", out var a) ? a.GetString()?.Trim().ToLowerInvariant() : null;
        if (string.IsNullOrEmpty(email))
        {
            return null;
        }

        var name = ea.TryGetProperty("name", out var n) ? n.GetString() : null;
        string? text = null, html = null;
        if (item.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            var content = body.TryGetProperty("content", out var c) ? c.GetString() : null;
            if (string.Equals(body.TryGetProperty("contentType", out var ct) ? ct.GetString() : null, "html", StringComparison.OrdinalIgnoreCase))
            {
                html = content;
            }
            else
            {
                text = content;
            }
        }

        string? Header(string headerName) => item.TryGetProperty("internetMessageHeaders", out var headers) && headers.ValueKind == JsonValueKind.Array
            ? headers.EnumerateArray().FirstOrDefault(h => string.Equals(h.GetProperty("name").GetString(), headerName, StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } h
                ? h.GetProperty("value").GetString()
                : null
            : null;

        var received = item.TryGetProperty("receivedDateTime", out var r) && DateTime.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var rd) ? rd : DateTime.UtcNow;
        return new InboundEmail(
            item.GetProperty("id").GetString()!,
            item.TryGetProperty("internetMessageId", out var im) ? im.GetString()?.Trim() : null,
            Header("In-Reply-To")?.Trim(),
            GmailInboxClient.SplitReferences(Header("References")),
            email, name, item.TryGetProperty("subject", out var s) ? s.GetString() ?? string.Empty : string.Empty,
            text, html, received, attachments);
    }

    private async Task<List<InboundEmailAttachment>> LoadAttachmentsAsync(string accessToken, string messageId, CancellationToken cancellationToken)
    {
        var result = new List<InboundEmailAttachment>();
        var page = await GetAsync($"{Graph}/messages/{Uri.EscapeDataString(messageId)}/attachments", accessToken, cancellationToken);
        foreach (var attachment in page.GetProperty("value").EnumerateArray())
        {
            // Only file attachments carry bytes (item / reference attachments do not).
            if (attachment.TryGetProperty("@odata.type", out var type) && type.GetString() != "#microsoft.graph.fileAttachment")
            {
                continue;
            }

            if ((attachment.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytesLength) && bytesLength > MaxAttachmentBytes)
                || !attachment.TryGetProperty("contentBytes", out var content) || content.GetString() is not { } base64)
            {
                continue;
            }

            result.Add(new InboundEmailAttachment(
                attachment.TryGetProperty("name", out var n) ? n.GetString() ?? "attachment" : "attachment",
                attachment.TryGetProperty("contentType", out var ct) ? ct.GetString() ?? "application/octet-stream" : "application/octet-stream",
                Convert.FromBase64String(base64),
                attachment.TryGetProperty("isInline", out var inline) && inline.ValueKind == JsonValueKind.True));
        }

        return result;
    }

    public async Task<OAuthTokenResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var tenant = configuration["MICROSOFT_TENANT_ID"] ?? "common";
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync($"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = configuration["MICROSOFT_CLIENT_ID"] ?? string.Empty,
                ["client_secret"] = configuration["MICROSOFT_CLIENT_SECRET"] ?? string.Empty,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
                ["scope"] = "offline_access Mail.Read Mail.Send",
            }), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException("Microsoft token endpoint is unreachable") { IsTimeout = true };
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ExternalServiceException("Microsoft rejected the refresh token") { ProviderStatusCode = response.StatusCode == System.Net.HttpStatusCode.BadRequest ? 401 : (int)response.StatusCode };
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var access = doc.RootElement.GetProperty("access_token").GetString()!;
        var expires = doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
        return new OAuthTokenResult(access, doc.RootElement.TryGetProperty("refresh_token", out var r) ? r.GetString() : null, DateTime.UtcNow.AddSeconds(expires));
    }

    private async Task<JsonElement> GetAsync(string url, string accessToken, CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        client.DefaultRequestHeaders.Add("Prefer", "outlook.body-content-type=\"html\"");
        HttpResponseMessage response;
        string body;
        try
        {
            response = await client.GetAsync(url, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Microsoft Graph read failed to complete");
            throw new ExternalServiceException("Microsoft Graph request timed out or is unreachable") { IsTimeout = true };
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Microsoft Graph rejected a read: status={Status}", (int)response.StatusCode);
            throw new ExternalServiceException($"Microsoft Graph request failed ({(int)response.StatusCode})")
            {
                ProviderStatusCode = (int)response.StatusCode,
                RetryAfterSeconds = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalSeconds : null,
            };
        }

        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
