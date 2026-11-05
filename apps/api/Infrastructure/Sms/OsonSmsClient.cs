using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Sms;

// OsonSMS (Khujand, Tajikistan). UNVERIFIED against the official protocol PDF (it could not be read automatically) - built from the
// public SDK description: GET {OSON_SMS_SERVER or https://api.osonsms.com/sendsms_v1.php}?login&from&phone_number&msg&txn_id[&str_hash],
// Authorization: Bearer <token>, success body { msg_id, txn_id }, error body { error: { code, msg, error_type } }.
// str_hash = SHA-256 hex of "txn_id;login;from;phone_number;hash_secret" (separator per the SDK README). Delivery reports and
// inbound SMS are not described in the material available, so none are implemented for this provider.
public class OsonSmsClient(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<OsonSmsClient> logger) : ISmsProviderClient
{
    private const string DefaultServer = "https://api.osonsms.com/sendsms_v1.php";

    public SmsProviderType Provider => SmsProviderType.OsonSms;

    public async Task<SmsSendResult> SendAsync(IReadOnlyDictionary<string, string> credentials, string senderId, string to, string text, string? callbackUrl, CancellationToken cancellationToken = default)
    {
        var login = credentials.GetValueOrDefault("login") ?? throw new UnauthorizedAppException("Reconnect your SMS account");
        var token = credentials.GetValueOrDefault("token") ?? throw new UnauthorizedAppException("Reconnect your SMS account");
        var txnId = Guid.NewGuid().ToString("N");

        var query = HttpUtility.ParseQueryString(string.Empty);
        query["login"] = login;
        query["from"] = senderId;
        query["phone_number"] = to;
        query["msg"] = text;
        query["txn_id"] = txnId;
        if (credentials.GetValueOrDefault("hashSecret") is { Length: > 0 } secret)
        {
            query["str_hash"] = Hash(txnId, login, senderId, to, secret);
        }

        var server = configuration["OSON_SMS_SERVER"] is { Length: > 0 } s ? s : DefaultServer;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{server}?{query}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);

        var (response, body) = await SmsHttp.SendAsync(client, request, logger, "OsonSMS", cancellationToken);
        var (messageId, error) = Parse(body);
        if (!response.IsSuccessStatusCode || error is not null)
        {
            throw SmsHttp.Rejected(logger, "OsonSMS", response, error);
        }

        return new SmsSendResult(messageId ?? txnId);
    }

    public static string Hash(string txnId, string login, string sender, string phone, string secret)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', txnId, login, sender, phone, secret)));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static (string? MessageId, string? Error) Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                return (null, error.TryGetProperty("msg", out var m) ? m.GetString() : "OsonSMS reported an error");
            }

            return (doc.RootElement.TryGetProperty("msg_id", out var id) ? id.ToString() : null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
