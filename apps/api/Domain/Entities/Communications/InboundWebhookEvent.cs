namespace BusinessOS.Domain.Entities;

public enum InboundWebhookStatus
{
    Pending,
    Processing,
    Done,

    // Gave up after InboundWebhookEvent.MaxAttempts; kept for inspection / manual replay.
    Failed,
}

// Outbox row for an inbound provider webhook (WhatsApp / Telegram / Instagram / SMS callback).
// The controller writes it BEFORE answering 200, so a restart or crash cannot lose a message the
// provider already considers delivered; a worker then processes it with retries.
// Not tenant scoped: at ingestion time the owning company is not known yet.
public class InboundWebhookEvent
{
    public const int MaxAttempts = 8;

    public string Id { get; set; } = Guid.NewGuid().ToString();

    // "whatsapp" | "telegram" | "instagram" | "sms"
    public string Provider { get; set; } = string.Empty;

    // "message" | "reaction" | "update" | "callback"
    public string Kind { get; set; } = string.Empty;

    // Provider-level identity (ProviderMessageId, update_id, body hash). (Provider, DedupeKey) is unique
    // when set, so a provider retry of the same delivery is stored once.
    public string? DedupeKey { get; set; }

    public string Payload { get; set; } = string.Empty;
    public InboundWebhookStatus Status { get; set; } = InboundWebhookStatus.Pending;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; } = DateTime.UtcNow;

    // Lease while Processing; a crashed worker's rows become claimable again once it passes.
    public DateTime? LockedUntil { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAt { get; set; }
}
