using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// The inbound webhook outbox: stored before the 200, processed with retries, idempotent on the provider message id.
public class InboundWebhookOutboxTests
{
    private sealed class RecordingProcessor(Func<InboundWebhookEvent, Task>? handler = null) : IInboundWebhookProcessor
    {
        public List<string> Seen { get; } = [];

        public async Task ProcessAsync(InboundWebhookEvent e, CancellationToken ct = default)
        {
            Seen.Add(e.DedupeKey ?? e.Payload);
            if (handler is not null)
            {
                await handler(e);
            }
        }
    }

    private static InboundWebhookInbox Inbox(TestDb db) => new(db.Context, new SqliteUniqueViolationDetector());

    private static InboundWebhookRunner Runner(TestDb db, IInboundWebhookProcessor processor) =>
        new(db.Context, processor, NullLogger<InboundWebhookRunner>.Instance);

    private static List<InboundWebhookEvent> Rows(TestDb db) =>
        db.Context.InboundWebhookEvents.AsNoTracking().OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToList();

    // ---- storing ----

    [Fact]
    public async Task Enqueue_StoresThePayloadAsPending()
    {
        using var db = new TestDb();

        Assert.True(await Inbox(db).EnqueueAsync(WebhookProviders.WhatsApp, "message", "msg:1", "{}"));

        var row = Assert.Single(Rows(db));
        Assert.Equal(InboundWebhookStatus.Pending, row.Status);
        Assert.Equal(0, row.Attempts);
        Assert.Equal("msg:1", row.DedupeKey);
    }

    [Fact]
    public async Task Enqueue_SameProviderAndKey_IsStoredOnce_ButOtherProvidersAndNullKeysAreNot()
    {
        using var db = new TestDb();
        var inbox = Inbox(db);

        Assert.True(await inbox.EnqueueAsync(WebhookProviders.WhatsApp, "message", "msg:1", "a"));
        Assert.False(await inbox.EnqueueAsync(WebhookProviders.WhatsApp, "message", "msg:1", "a"));
        Assert.True(await inbox.EnqueueAsync(WebhookProviders.Telegram, "update", "msg:1", "b"));
        Assert.True(await inbox.EnqueueAsync(WebhookProviders.Sms, "callback", null, "c"));
        Assert.True(await inbox.EnqueueAsync(WebhookProviders.Sms, "callback", null, "c"));

        Assert.Equal(4, Rows(db).Count);
    }

    // ---- processing ----

    [Fact]
    public async Task Runner_ProcessesPendingRowsInArrivalOrder_AndMarksThemDone()
    {
        using var db = new TestDb();
        var inbox = Inbox(db);
        await inbox.EnqueueAsync("whatsapp", "message", "k1", "1");
        await Task.Delay(5);
        await inbox.EnqueueAsync("whatsapp", "message", "k2", "2");
        await Task.Delay(5);
        await inbox.EnqueueAsync("whatsapp", "message", "k3", "3");
        var processor = new RecordingProcessor();

        var handled = await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);

        Assert.Equal(3, handled);
        Assert.Equal(["k1", "k2", "k3"], processor.Seen);
        Assert.All(Rows(db), r =>
        {
            Assert.Equal(InboundWebhookStatus.Done, r.Status);
            Assert.NotNull(r.ProcessedAt);
            Assert.Null(r.LockedUntil);
            Assert.Equal(1, r.Attempts);
        });

        Assert.Equal(0, await Runner(db, processor).RunBatchAsync(10, CancellationToken.None)); // nothing left
    }

    [Fact]
    public async Task Rows_SurviveARestart_ANewRunnerPicksUpWhatTheOldProcessNeverHandled()
    {
        using var db = new TestDb();
        await Inbox(db).EnqueueAsync("telegram", "update", "u1", "{}");
        db.Context.ChangeTracker.Clear(); // "process restarted": nothing in memory, only the table

        var processor = new RecordingProcessor();
        await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);

        Assert.Equal(["u1"], processor.Seen);
    }

    [Fact]
    public async Task AFailingRow_IsRetriedWithBackoff_AndDoesNotBlockTheNextRow()
    {
        using var db = new TestDb();
        var inbox = Inbox(db);
        await inbox.EnqueueAsync("whatsapp", "message", "bad", "1");
        await Task.Delay(5);
        await inbox.EnqueueAsync("whatsapp", "message", "good", "2");
        var processor = new RecordingProcessor(e => e.DedupeKey == "bad" ? throw new InvalidOperationException("boom") : Task.CompletedTask);

        await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);

        var bad = Rows(db).Single(r => r.DedupeKey == "bad");
        var good = Rows(db).Single(r => r.DedupeKey == "good");
        Assert.Equal(InboundWebhookStatus.Done, good.Status);
        Assert.Equal(InboundWebhookStatus.Pending, bad.Status);
        Assert.Equal(1, bad.Attempts);
        Assert.Contains("boom", bad.LastError);
        Assert.True(bad.NextAttemptAt > DateTime.UtcNow.AddSeconds(2)); // backed off, not retried immediately

        // Not due yet: a second pass leaves it alone.
        Assert.Equal(0, await Runner(db, processor).RunBatchAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task ARetryThatSucceeds_EndsDone()
    {
        using var db = new TestDb();
        await Inbox(db).EnqueueAsync("whatsapp", "message", "k", "1");
        var fail = true;
        var processor = new RecordingProcessor(_ => fail ? throw new InvalidOperationException("transient") : Task.CompletedTask);

        await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);
        fail = false;
        db.Context.InboundWebhookEvents.ExecuteUpdate(s => s.SetProperty(e => e.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))); // time passes
        await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);

        var row = Assert.Single(Rows(db));
        Assert.Equal(InboundWebhookStatus.Done, row.Status);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task AfterMaxAttempts_TheRowIsParkedAsFailed()
    {
        using var db = new TestDb();
        await Inbox(db).EnqueueAsync("whatsapp", "message", "k", "1");
        var processor = new RecordingProcessor(_ => throw new InvalidOperationException("always"));

        for (var i = 0; i < InboundWebhookEvent.MaxAttempts; i++)
        {
            db.Context.InboundWebhookEvents.ExecuteUpdate(s => s.SetProperty(e => e.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
            await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);
        }

        var row = Assert.Single(Rows(db));
        Assert.Equal(InboundWebhookStatus.Failed, row.Status);
        Assert.Equal(InboundWebhookEvent.MaxAttempts, row.Attempts);
        Assert.Equal(InboundWebhookEvent.MaxAttempts, processor.Seen.Count);
        Assert.Equal(0, await Runner(db, processor).RunBatchAsync(10, CancellationToken.None)); // parked rows are not picked again
    }

    [Fact]
    public async Task ACrashedWorkersRow_IsReclaimedOnlyAfterItsLeaseExpires()
    {
        using var db = new TestDb();
        await Inbox(db).EnqueueAsync("whatsapp", "message", "k", "1");
        // A worker claimed it and died: Processing with a lease.
        db.Context.InboundWebhookEvents.ExecuteUpdate(s => s
            .SetProperty(e => e.Status, InboundWebhookStatus.Processing)
            .SetProperty(e => e.Attempts, 1)
            .SetProperty(e => e.LockedUntil, DateTime.UtcNow.AddMinutes(4)));
        var processor = new RecordingProcessor();

        Assert.Equal(0, await Runner(db, processor).RunBatchAsync(10, CancellationToken.None)); // lease still held

        db.Context.InboundWebhookEvents.ExecuteUpdate(s => s.SetProperty(e => e.LockedUntil, DateTime.UtcNow.AddSeconds(-1)));
        Assert.Equal(1, await Runner(db, processor).RunBatchAsync(10, CancellationToken.None));

        Assert.Equal(InboundWebhookStatus.Done, Assert.Single(Rows(db)).Status);
        Assert.Equal(2, Assert.Single(Rows(db)).Attempts);
    }

    [Fact]
    public async Task Purge_RemovesOldFinishedRows_ButKeepsPendingAndRecentOnes()
    {
        using var db = new TestDb();
        var old = DateTime.UtcNow.AddDays(-10);
        db.Context.InboundWebhookEvents.AddRange(
            new InboundWebhookEvent { Provider = "x", Kind = "k", DedupeKey = "old-done", Payload = "", Status = InboundWebhookStatus.Done, ProcessedAt = old },
            new InboundWebhookEvent { Provider = "x", Kind = "k", DedupeKey = "recent-done", Payload = "", Status = InboundWebhookStatus.Done, ProcessedAt = DateTime.UtcNow },
            new InboundWebhookEvent { Provider = "x", Kind = "k", DedupeKey = "old-failed", Payload = "", Status = InboundWebhookStatus.Failed, ProcessedAt = old },
            new InboundWebhookEvent { Provider = "x", Kind = "k", DedupeKey = "pending", Payload = "", CreatedAt = old });
        db.Context.SaveChanges();

        var purged = await Runner(db, new RecordingProcessor()).PurgeAsync(TimeSpan.FromDays(7), TimeSpan.FromDays(30), CancellationToken.None);

        Assert.Equal(1, purged);
        Assert.Equal(["old-failed", "pending", "recent-done"], Rows(db).Select(r => r.DedupeKey).Order());
    }

    // ---- idempotency end to end ----

    [Fact]
    public async Task TheSameWhatsAppMessageDeliveredTwice_ProducesOneCommunication_EvenIfBothRowsAreStored()
    {
        using var db = new TestDb();
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        db.Context.WhatsAppAccounts.Add(new WhatsAppAccount
        {
            CompanyId = company.Id, PhoneNumberId = "pn", WabaId = "w", EncryptedAccessToken = new FakeTokenCipher().Encrypt("t"), IsActive = true,
        });
        db.Context.SaveChanges();

        var notifications = new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
        var whatsApp = new WhatsAppService(db.Context, new FakeWhatsAppClient(), new FakeTokenCipher(), new FakeRealtimeNotifier(),
            new AuditLogService(db.Context), notifications, NullLogger<WhatsAppService>.Instance, new SqliteUniqueViolationDetector());
        var processor = new InboundWebhookProcessor(whatsApp, null!, null!, null!);

        var message = new IncomingWhatsAppMessage("wamid.1", "pn", "992900000001", "hello", DateTime.UtcNow, "Anna");
        var payload = InboundWebhookProcessor.Write(message);
        // The inbox would refuse the second delivery; store both anyway to prove the service is idempotent on its own.
        db.Context.InboundWebhookEvents.AddRange(
            new InboundWebhookEvent { Provider = "whatsapp", Kind = "message", DedupeKey = "msg:wamid.1", Payload = payload },
            new InboundWebhookEvent { Provider = "whatsapp", Kind = "message", DedupeKey = null, Payload = payload });
        db.Context.SaveChanges();

        await Runner(db, processor).RunBatchAsync(10, CancellationToken.None);

        Assert.All(Rows(db), r => Assert.Equal(InboundWebhookStatus.Done, r.Status));
        var communication = Assert.Single(db.Context.Communications);
        Assert.Equal("wamid.1", communication.ProviderMessageId);
        Assert.Single(db.Context.Contacts);
    }

    [Fact]
    public void WhatsAppPayload_RoundTripsThroughJson_IncludingMedia()
    {
        var message = new IncomingWhatsAppMessage("id", "pn", "999", "caption", new DateTime(2026, 11, 9, 10, 0, 0, DateTimeKind.Utc), "Name",
            new IncomingWhatsAppMedia("image", "media-1", "image/jpeg", null, false));
        var row = new InboundWebhookEvent { Provider = "whatsapp", Kind = "message", Payload = InboundWebhookProcessor.Write(message) };

        var back = System.Text.Json.JsonSerializer.Deserialize<IncomingWhatsAppMessage>(row.Payload, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        Assert.Equal(message, back);
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(20, 900)]
    public void Backoff_DoublesFromFiveSecondsAndCapsAtFifteenMinutes(int attempts, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), InboundWebhookRunner.Backoff(attempts));
}
