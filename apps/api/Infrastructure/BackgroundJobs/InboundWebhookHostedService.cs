using BusinessOS.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.BackgroundJobs;

// Drains the inbound_webhook_events outbox. Polls once a second when idle (an indexed query on a
// small table), keeps going without a pause while there is work, and uses one DI scope per pass so
// a failed pass never leaks tracked entities into the next. Shutdown is a normal exit; any other
// failure is logged and the loop carries on (same rules as QueuedHostedService).
public class InboundWebhookHostedService(IServiceScopeFactory scopeFactory, ILogger<InboundWebhookHostedService> logger) : BackgroundService
{
    private const int BatchSize = 20;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PurgeEvery = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Yield();
            var lastPurge = DateTime.UtcNow;

            while (!stoppingToken.IsCancellationRequested)
            {
                var handled = 0;
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var runner = scope.ServiceProvider.GetRequiredService<InboundWebhookRunner>();
                    handled = await runner.RunBatchAsync(BatchSize, stoppingToken);

                    if (DateTime.UtcNow - lastPurge > PurgeEvery)
                    {
                        lastPurge = DateTime.UtcNow;
                        var purged = await runner.PurgeAsync(keepDone: TimeSpan.FromDays(7), keepFailed: TimeSpan.FromDays(30), stoppingToken);
                        if (purged > 0)
                        {
                            logger.LogInformation("Purged {Count} finished inbound webhook rows", purged);
                        }
                    }
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested
                                           && ex is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Inbound webhook pass failed; retrying");
                }

                if (handled == 0)
                {
                    await Task.Delay(IdleDelay, stoppingToken);
                }
            }
        }
        catch (Exception ex) when (stoppingToken.IsCancellationRequested
                                   && ex is OperationCanceledException or ObjectDisposedException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Inbound webhook loop terminated unexpectedly");
        }
    }
}
