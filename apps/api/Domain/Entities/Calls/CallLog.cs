using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// One internal call between two CRM users (audio or video over WebRTC; the media never touches our servers - only the
// signaling does, see CallService). Calls to customers over Telegram/Instagram/WhatsApp are not possible through their
// public APIs and are not modelled here.
public class CallLog : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string CallerUserId { get; set; } = string.Empty;
    public User CallerUser { get; set; } = null!;
    public string CalleeUserId { get; set; } = string.Empty;
    public User CalleeUser { get; set; } = null!;
    public bool IsVideo { get; set; }
    public CallStatus Status { get; set; } = CallStatus.Ringing;
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? AnsweredAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public int? DurationSec { get; set; }
    // hangup | cancelled | timeout | offline | busy | rejected | disconnected
    public string? EndReason { get; set; }
}
