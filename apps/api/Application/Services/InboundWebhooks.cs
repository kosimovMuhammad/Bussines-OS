using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public static class WebhookProviders
{
    public const string WhatsApp = "whatsapp";
    public const string Telegram = "telegram";
    public const string Instagram = "instagram";
    public const string Sms = "sms";
}

// Durable replacement for queueing inbound webhooks on the in-memory BackgroundTaskQueue.
public interface IInboundWebhookInbox
{
    // Stores the delivery. Returns false (and stores nothing) when the same (provider, dedupeKey) is already there.
    Task<bool> EnqueueAsync(string provider, string kind, string? dedupeKey, string payload, CancellationToken ct = default);
}

public interface IInboundWebhookProcessor
{
    Task ProcessAsync(InboundWebhookEvent webhookEvent, CancellationToken ct = default);
}

public class InboundWebhookInbox(IAppDbContext db, IUniqueViolationDetector uniqueViolations) : IInboundWebhookInbox
{
    public async Task<bool> EnqueueAsync(string provider, string kind, string? dedupeKey, string payload, CancellationToken ct = default)
    {
        if (dedupeKey is not null && await db.InboundWebhookEvents.AnyAsync(e => e.Provider == provider && e.DedupeKey == dedupeKey, ct))
        {
            return false;
        }

        var entry = new InboundWebhookEvent { Provider = provider, Kind = kind, DedupeKey = dedupeKey, Payload = payload };
        db.InboundWebhookEvents.Add(entry);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (dedupeKey is not null && uniqueViolations.IsUniqueViolation(ex))
        {
            // Two deliveries of the same message raced past the AnyAsync check; the unique index decided.
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}

public record TelegramWebhookPayload(string Secret, string Body);

public record SmsCallbackPayload(string Secret, string Body);

// Routes a stored delivery to the service that has always handled it. Those services are already
// idempotent on the provider's message id, which is what makes at-least-once delivery safe.
public class InboundWebhookProcessor(
    IWhatsAppService whatsApp,
    ITelegramService telegram,
    IInstagramService instagram,
    ISmsService sms) : IInboundWebhookProcessor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task ProcessAsync(InboundWebhookEvent e, CancellationToken ct = default) => (e.Provider, e.Kind) switch
    {
        (WebhookProviders.WhatsApp, "message") => whatsApp.ProcessIncomingMessageAsync(Read<IncomingWhatsAppMessage>(e), ct),
        (WebhookProviders.WhatsApp, "reaction") => whatsApp.ProcessIncomingReactionAsync(Read<IncomingWhatsAppReaction>(e), ct),
        (WebhookProviders.Telegram, "update") => ProcessTelegramAsync(Read<TelegramWebhookPayload>(e), ct),
        (WebhookProviders.Instagram, "update") => instagram.ProcessWebhookAsync(e.Payload, ct),
        (WebhookProviders.Sms, "callback") => ProcessSmsAsync(Read<SmsCallbackPayload>(e), ct),
        _ => throw new InvalidOperationException($"Unknown inbound webhook {e.Provider}/{e.Kind}"),
    };

    private Task ProcessTelegramAsync(TelegramWebhookPayload p, CancellationToken ct) => telegram.ProcessWebhookAsync(p.Secret, p.Body, ct);

    private Task ProcessSmsAsync(SmsCallbackPayload p, CancellationToken ct) => sms.ProcessCallbackAsync(p.Secret, p.Body, ct);

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Json);

    private static T Read<T>(InboundWebhookEvent e) =>
        JsonSerializer.Deserialize<T>(e.Payload, Json) ?? throw new InvalidOperationException($"Empty {e.Provider}/{e.Kind} payload");
}

// Claims due rows and processes them one at a time in arrival order (the single-consumer ordering the
// old channel had). A failure is retried with exponential backoff and parked as Failed after MaxAttempts.
public class InboundWebhookRunner(IAppDbContext db, IInboundWebhookProcessor processor, ILogger<InboundWebhookRunner> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, Math.Max(attempts - 1, 0)), 15 * 60));

    // Returns how many rows were handled (success or failure) in this pass.
    public async Task<int> RunBatchAsync(int batchSize, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var ids = await db.InboundWebhookEvents
            .Where(e => (e.Status == InboundWebhookStatus.Pending && e.NextAttemptAt <= now)
                        || (e.Status == InboundWebhookStatus.Processing && e.LockedUntil < now))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .Select(e => e.Id).Take(batchSize).ToListAsync(ct);

        var handled = 0;
        foreach (var id in ids)
        {
            // Atomic claim: only one worker (or process) wins the UPDATE for a given row.
            var claimed = await db.InboundWebhookEvents
                .Where(e => e.Id == id
                            && ((e.Status == InboundWebhookStatus.Pending && e.NextAttemptAt <= now)
                                || (e.Status == InboundWebhookStatus.Processing && e.LockedUntil < now)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, InboundWebhookStatus.Processing)
                    .SetProperty(e => e.LockedUntil, now + Lease)
                    .SetProperty(e => e.Attempts, e => e.Attempts + 1), ct);
            if (claimed == 0)
            {
                continue;
            }

            db.ChangeTracker.Clear();
            var row = await db.InboundWebhookEvents.SingleAsync(e => e.Id == id, ct);
            try
            {
                await processor.ProcessAsync(row, ct);
                db.ChangeTracker.Clear();
                await Mark(id, InboundWebhookStatus.Done, null, null, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear(); // drop whatever half-finished state the processor left tracked
                var attempts = row.Attempts;
                var final = attempts >= InboundWebhookEvent.MaxAttempts;
                logger.LogError(ex, "Inbound {Provider}/{Kind} webhook {Id} failed (attempt {Attempt}/{Max}){Giveup}",
                    row.Provider, row.Kind, id, attempts, InboundWebhookEvent.MaxAttempts, final ? "; giving up" : "; will retry");
                await Mark(id, final ? InboundWebhookStatus.Failed : InboundWebhookStatus.Pending, Truncate(ex.ToString()), final ? null : DateTime.UtcNow + Backoff(attempts), ct);
            }

            handled++;
        }

        db.ChangeTracker.Clear();
        return handled;
    }

    // Finished rows are only kept long enough to debug / replay.
    public Task<int> PurgeAsync(TimeSpan keepDone, TimeSpan keepFailed, CancellationToken ct)
    {
        var doneBefore = DateTime.UtcNow - keepDone;
        var failedBefore = DateTime.UtcNow - keepFailed;
        return db.InboundWebhookEvents
            .Where(e => (e.Status == InboundWebhookStatus.Done && e.ProcessedAt < doneBefore)
                        || (e.Status == InboundWebhookStatus.Failed && e.ProcessedAt < failedBefore))
            .ExecuteDeleteAsync(ct);
    }

    private Task<int> Mark(string id, InboundWebhookStatus status, string? error, DateTime? nextAttempt, CancellationToken ct)
    {
        var finished = status is InboundWebhookStatus.Done or InboundWebhookStatus.Failed;
        var processedAt = finished ? DateTime.UtcNow : (DateTime?)null;
        return db.InboundWebhookEvents.Where(e => e.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, status)
            .SetProperty(e => e.LockedUntil, (DateTime?)null)
            .SetProperty(e => e.LastError, error)
            .SetProperty(e => e.ProcessedAt, processedAt)
            .SetProperty(e => e.NextAttemptAt, nextAttempt ?? DateTime.UtcNow), ct);
    }

    private static string Truncate(string s) => s.Length <= 4000 ? s : s[..4000];
}
