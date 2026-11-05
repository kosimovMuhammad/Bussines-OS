using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Sms;

// sms.to: POST https://api.sms.to/sms/send, Authorization: Bearer <api key>, JSON { message, to (+E.164), sender_id, callback_url }
// (request format confirmed on the provider's own site; the response shape is not in the readable docs, so the message id is
// read tolerantly from message_id / id).
public class SmsToClient(IHttpClientFactory httpClientFactory, ILogger<SmsToClient> logger) : ISmsProviderClient
{
    public SmsProviderType Provider => SmsProviderType.SmsTo;

    public async Task<SmsSendResult> SendAsync(IReadOnlyDictionary<string, string> credentials, string senderId, string to, string text, string? callbackUrl, CancellationToken cancellationToken = default)
    {
        var apiKey = credentials.GetValueOrDefault("apiKey") ?? throw new UnauthorizedAppException("Reconnect your SMS account");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.sms.to/sms/send")
        {
            Content = JsonContent.Create(new { message = text, to = "+" + to, sender_id = senderId, callback_url = callbackUrl }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);

        var (response, body) = await SmsHttp.SendAsync(client, request, logger, "sms.to", cancellationToken);
        string? messageId = null;
        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                messageId = doc.RootElement.TryGetProperty("message_id", out var m) ? m.ToString() : doc.RootElement.TryGetProperty("id", out var i) ? i.ToString() : null;
                error = doc.RootElement.TryGetProperty("message", out var msg) && !response.IsSuccessStatusCode ? msg.ToString() : null;
            }
        }
        catch (JsonException)
        {
            // non-JSON body: rely on the status code
        }

        if (!response.IsSuccessStatusCode)
        {
            throw SmsHttp.Rejected(logger, "sms.to", response, error);
        }

        return new SmsSendResult(messageId);
    }
}
