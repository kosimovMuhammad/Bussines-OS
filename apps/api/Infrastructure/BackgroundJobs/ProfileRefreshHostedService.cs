using BusinessOS.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.BackgroundJobs;

// Every 2 minutes: fetch names/avatars for new conversations and refresh the ones older than 7 days
// (ProfileRefreshService owns the retry/back-off bookkeeping). Small batches keep each tick short and
// respect provider rate limits; a backlog (e.g. the first run after the migration) drains over a few ticks.
public class ProfileRefreshHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<ProfileRefreshHostedService> logger) : PeriodicBackgroundService(scopeFactory, logger)
{
    private const int BatchSize = 20;

    protected override string JobName => "Contact profile refresh";

    protected override TimeSpan Interval => TimeSpan.FromMinutes(2);

    protected override bool RunOnStartup => true;

    protected override Task RunTickAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<IProfileRefreshService>().RefreshDueAsync(BatchSize, cancellationToken);
}
