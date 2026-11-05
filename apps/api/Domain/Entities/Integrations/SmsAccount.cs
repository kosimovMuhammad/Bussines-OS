using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// A company's SMS gateway connection. Credentials (login / token / api key ...) are one encrypted JSON blob
// (ITokenCipher, AES-256-GCM) and are never returned by the API. WebhookSecret is the unguessable path segment of
// the delivery-status / inbound callback URL (/webhooks/sms/{secret}) - same idea as the Telegram bot webhook secret.
public class SmsAccount : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public SmsProviderType Provider { get; set; }
    public string EncryptedCredentials { get; set; } = string.Empty;
    // Alphanumeric sender name or short code registered with the provider.
    public string SenderId { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = Guid.NewGuid().ToString("N");
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
