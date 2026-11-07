using BusinessOS.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.BackgroundJobs;

// One pass shortly after startup (idempotent): re-attaches legacy Telegram threads to their chat link where one exists.
public class ConversationLinkRepairHostedService(IServiceScopeFactory scopeFactory, ILogger<ConversationLinkRepairHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IConversationLinkRepair>().RunAsync(stoppingToken);
            if (result.Reattached + result.ResolvedViaContactLink + result.ReadOnly > 0)
            {
                logger.LogInformation("Legacy Telegram conversations: {Reattached} re-attached to their chat link, {ViaContact} resolved through the contact's chat link, {ReadOnly} read-only (no chat link)",
                    result.Reattached, result.ResolvedViaContactLink, result.ReadOnly);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Legacy conversation link repair failed; it will run again on the next start");
        }
    }
}
