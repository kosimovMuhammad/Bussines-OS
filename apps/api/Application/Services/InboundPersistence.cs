using BusinessOS.Application.Abstraction;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

// Race-safe persistence for inbound provider events. Webhooks are delivered at-least-once and can
// race each other, so "AnyAsync(providerMessageId) then Save" alone is not enough: two deliveries
// can both pass the check. The unique index is the real arbiter; this turns its violation into a
// normal outcome. AnyAsync stays as a cheap fast path.
public static class InboundPersistence
{
    // 1 initial attempt + 1 retry. A unique violation means either (a) the message itself was
    // already stored by a concurrent/earlier delivery - the retry's fast path sees it and skips - or
    // (b) a different row raced us (e.g. two first messages creating the same chat link) - the retry
    // finds that row and proceeds. A second violation is not expected; the event is dropped.
    private const int MaxAttempts = 2;

    // Saves; on a unique violation discards ALL pending changes (the failed SaveChanges was one
    // transaction, so nothing was written) and returns false so the caller re-runs from fresh state.
    public static async Task<bool> TrySaveAsync(IAppDbContext db, IUniqueViolationDetector detector, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (detector.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    // attempt() returns true when finished (stored, or deliberately skipped) and false when its save
    // hit a unique violation and should be re-run against a fresh change tracker.
    public static async Task RunAsync(Func<Task<bool>> attempt, ILogger logger, string source)
    {
        for (var number = 1; number <= MaxAttempts; number++)
        {
            if (await attempt())
            {
                return;
            }

            logger.LogInformation("{Source}: unique violation on save (duplicate or concurrent delivery); attempt {Attempt}/{Max}", source, number, MaxAttempts);
        }

        logger.LogWarning("{Source}: event still conflicted after {Max} attempts; dropping it as a duplicate", source, MaxAttempts);
    }
}
