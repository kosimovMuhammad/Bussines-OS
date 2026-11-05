using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Abstraction;

// What every SMS gateway adapter returns for a send. MessageId is the provider's id (used to match delivery reports).
public record SmsSendResult(string? MessageId);

// One adapter per gateway (OsonSMS, sms.to, ...). Credentials arrive decrypted as a string map (the keys each provider
// needs are listed by SmsProviderCatalog). Failures are ExternalServiceException with ProviderStatusCode set so the
// shared ExternalSendErrorMapper can classify them (401 reconnect / 422 rejected / 429 rate limit / timeout -> 503).
public interface ISmsProviderClient
{
    SmsProviderType Provider { get; }

    // to = digits with country code (e.g. 992900000001). callbackUrl = where the provider should post delivery reports.
    Task<SmsSendResult> SendAsync(IReadOnlyDictionary<string, string> credentials, string senderId, string to, string text, string? callbackUrl, CancellationToken cancellationToken = default);
}
