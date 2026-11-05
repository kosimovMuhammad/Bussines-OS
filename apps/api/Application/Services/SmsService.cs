using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public record SmsProviderFieldDto(string Key, string Label, bool Required, bool Secret);

// Verified = the request/response format was confirmed against the provider's OFFICIAL, readable documentation.
public record SmsProviderDto(string Id, string Name, string Country, string DocsUrl, bool Verified, string Notes, IReadOnlyList<SmsProviderFieldDto> Fields);

public record SmsAccountDto(string Id, string Provider, string SenderId, bool IsActive, string CallbackUrl, DateTime CreatedAt);

// Credentials: the keys listed for the provider by GET /sms/providers.
public record ConnectSmsAccountRequest(string Provider, string SenderId, Dictionary<string, string> Credentials);

public class ConnectSmsAccountRequestValidator : AbstractValidator<ConnectSmsAccountRequest>
{
    public ConnectSmsAccountRequestValidator()
    {
        RuleFor(x => x.Provider).NotEmpty();
        RuleFor(x => x.SenderId).NotEmpty().MaximumLength(32);
        RuleFor(x => x.Credentials).NotNull();
    }
}

public static class SmsProviderCatalog
{
    public static readonly IReadOnlyList<SmsProviderDto> All =
    [
        new("OsonSms", "OsonSMS", "Tajikistan (Khujand)", "https://osonsms.com (developer section: sms-api-documentation.pdf)", Verified: false,
            "Tajik gateway. Implemented from the public SDK description (GET https://api.osonsms.com/sendsms_v1.php, login, from, phone_number, msg, txn_id, optional SHA-256 str_hash, Bearer token). " +
            "The official protocol PDF could not be read automatically - confirm the hash field order and delivery-report support with OsonSMS before relying on it in production.",
            [new("login", "Login", true, false), new("token", "API token", true, true), new("hashSecret", "Hash secret (if your terminal requires str_hash)", false, true)]),
        new("SmsTo", "sms.to", "International (covers Tajikistan)", "https://developers.sms.to", Verified: false,
            "Documented REST API: POST https://api.sms.to/sms/send with Bearer key and JSON { message, to, sender_id, callback_url }. " +
            "Delivery-report payload fields are not in the readable docs; the callback parser is deliberately tolerant.",
            [new("apiKey", "API key", true, true)]),
    ];

    public static SmsProviderDto? Find(string id) => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

public interface ISmsService
{
    IReadOnlyList<SmsProviderDto> ListProviders();
    Task<IReadOnlyList<SmsAccountDto>> ListAccountsAsync(string companyId, CancellationToken cancellationToken = default);
    Task<SmsAccountDto> ConnectAsync(string companyId, string actorUserId, ConnectSmsAccountRequest request, CancellationToken cancellationToken = default);
    Task DisconnectAsync(string companyId, string actorUserId, string id, CancellationToken cancellationToken = default);
    Task ProcessCallbackAsync(string webhookSecret, string rawJson, CancellationToken cancellationToken = default);
}

// Tajik SMS numbers: stored/entered as "+992 90 000 0001", "992900000001", "00992...", "900000001" -> digits with the 992
// country code (12 digits). Other countries pass through if they look like E.164 (11-15 digits).
public static class SmsPhone
{
    public static string Normalize(string? raw)
    {
        var digits = WhatsAppPhoneNumberNormalizer.NormalizeForMatching(raw);
        var ok = digits.StartsWith("992", StringComparison.Ordinal) ? digits.Length == 12 : digits.Length is >= 11 and <= 15;
        return ok && digits.All(char.IsDigit)
            ? digits
            : throw new CodedAppException("invalid_sms_number", "This phone number cannot receive SMS (expected a Tajik +992 number or full international number).", 422);
    }
}

public class SmsService(
    IAppDbContext db,
    ITokenCipher tokenCipher,
    IAuditLogService auditLog,
    Microsoft.Extensions.Configuration.IConfiguration configuration,
    ILogger<SmsService> logger,
    IChatEventPublisher? events = null) : ISmsService
{
    public IReadOnlyList<SmsProviderDto> ListProviders() => SmsProviderCatalog.All;

    public async Task<IReadOnlyList<SmsAccountDto>> ListAccountsAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var accounts = await db.SmsAccounts.Where(a => a.CompanyId == companyId).OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken);
        return accounts.Select(ToDto).ToList();
    }

    public async Task<SmsAccountDto> ConnectAsync(string companyId, string actorUserId, ConnectSmsAccountRequest request, CancellationToken cancellationToken = default)
    {
        var info = SmsProviderCatalog.Find(request.Provider) ?? throw new BadRequestException("Unknown SMS provider");
        var credentials = request.Credentials ?? [];
        foreach (var field in info.Fields.Where(f => f.Required))
        {
            if (!credentials.TryGetValue(field.Key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                throw new CodedAppException("sms_credentials_incomplete", $"Missing credential '{field.Key}'.", 422);
            }
        }

        // Keep only the keys the provider defines (nothing else is stored).
        var kept = info.Fields.Where(f => credentials.ContainsKey(f.Key) && !string.IsNullOrWhiteSpace(credentials[f.Key])).ToDictionary(f => f.Key, f => credentials[f.Key].Trim());
        var provider = Enum.Parse<SmsProviderType>(info.Id);

        var account = new SmsAccount
        {
            CompanyId = companyId, Provider = provider, SenderId = request.SenderId.Trim(),
            EncryptedCredentials = tokenCipher.Encrypt(JsonSerializer.Serialize(kept)),
        };
        db.SmsAccounts.Add(account);
        auditLog.Log(companyId, actorUserId, "sms_account.connected", "SmsAccount", account.Id, new { Provider = info.Id, account.SenderId });
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(account);
    }

    public async Task DisconnectAsync(string companyId, string actorUserId, string id, CancellationToken cancellationToken = default)
    {
        var account = await db.SmsAccounts.FirstOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("SMS account not found");
        db.SmsAccounts.Remove(account);
        auditLog.Log(companyId, actorUserId, "sms_account.disconnected", "SmsAccount", id, new { account.Provider });
        await db.SaveChangesAsync(cancellationToken);
    }

    // Delivery report (and, when a provider offers it, inbound SMS) posted to /webhooks/sms/{secret}. The payload format
    // differs per gateway and is only partly documented, so the parser is tolerant: it looks for the provider message id
    // and a status word under the usual key names, and ignores what it does not understand.
    public async Task ProcessCallbackAsync(string webhookSecret, string rawJson, CancellationToken cancellationToken = default)
    {
        var account = await db.SmsAccounts.IgnoreQueryFilters().FirstOrDefaultAsync(a => a.WebhookSecret == webhookSecret && a.IsActive, cancellationToken);
        if (account is null)
        {
            logger.LogWarning("SMS callback for an unknown or inactive account");
            return;
        }

        var (messageId, status) = ParseReport(rawJson);
        if (messageId is null || status is null)
        {
            logger.LogInformation("SMS callback for company {CompanyId} had no recognizable delivery report", account.CompanyId);
            return;
        }

        var message = await db.Communications.IgnoreQueryFilters().FirstOrDefaultAsync(
            m => m.CompanyId == account.CompanyId && m.Channel == CommunicationChannel.Sms && m.ProviderMessageId == messageId, cancellationToken);
        if (message is null)
        {
            return;
        }

        // Status only moves forward (Queued/Sent -> Delivered | Failed); a late "sent" never overwrites "delivered".
        if (status == CommunicationStatus.Delivered && message.Status != CommunicationStatus.Delivered)
        {
            message.Status = CommunicationStatus.Delivered;
            message.DeliveredAt = DateTime.UtcNow;
        }
        else if (status == CommunicationStatus.Failed && message.Status is not (CommunicationStatus.Delivered or CommunicationStatus.Failed))
        {
            message.Status = CommunicationStatus.Failed;
            message.ErrorCode = "sms_delivery_failed";
        }
        else
        {
            return;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (events is not null)
        {
            await events.MessageAsync("MessageUpdated", account.CompanyId, message.Id, cancellationToken);
        }
    }

    public static (string? MessageId, CommunicationStatus? Status) ParseReport(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
            }

            string? Find(params string[] keys)
            {
                foreach (var key in keys)
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        {
                            return prop.Value.ToString();
                        }
                    }
                }

                return null;
            }

            var id = Find("message_id", "messageId", "msg_id", "id");
            var word = Find("status", "state", "dlr_status", "delivery_status")?.ToLowerInvariant();
            CommunicationStatus? status = word switch
            {
                null => null,
                _ when word.Contains("undeliver") || word.Contains("fail") || word.Contains("reject") || word.Contains("expire") || word.Contains("error") => CommunicationStatus.Failed,
                _ when word.Contains("deliver") => CommunicationStatus.Delivered,
                _ => null,
            };
            return (id, status);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private SmsAccountDto ToDto(SmsAccount a)
    {
        var publicUrl = configuration["PUBLIC_URL"]?.TrimEnd('/') ?? string.Empty;
        return new SmsAccountDto(a.Id, a.Provider.ToString(), a.SenderId, a.IsActive, $"{publicUrl}/webhooks/sms/{a.WebhookSecret}", a.CreatedAt);
    }
}
