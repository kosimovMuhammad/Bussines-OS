using BusinessOS.Domain.Interfaces;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Domain.Entities;

public class OAuthConnection : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string UserId { get; set; } = string.Empty;
    public User User { get; set; } = null!;
    public OAuthProvider Provider { get; set; }
    public string EncryptedAccessToken { get; set; } = string.Empty;
    public string? EncryptedRefreshToken { get; set; }
    public string? Scope { get; set; }
    public DateTime? ExpiresAt { get; set; }

    // Inbound mail sync (Gmail history id / last Graph receivedDateTime). Null = nothing synced yet (first run reads the last 7 days).
    public string? EmailSyncCursor { get; set; }
    public DateTime? EmailSyncedAt { get; set; }
    // Last sync problem in words the UI can show (never contains tokens or message content); null = healthy.
    public string? EmailSyncError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
