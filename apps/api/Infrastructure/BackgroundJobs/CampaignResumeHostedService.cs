using BusinessOS.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.BackgroundJobs;

// Once, shortly after start: campaigns that were still sending when the API stopped are queued again
// (their sent recipients are not touched, so nobody gets the message twice).
public class CampaignResumeHostedService(IServiceScopeFactory scopeFactory, ILogger<CampaignResumeHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<CampaignsService>().ResumeSendingAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Resuming campaigns after start failed");
        }
    }
}
