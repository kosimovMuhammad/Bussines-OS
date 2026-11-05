using BusinessOS.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.BackgroundJobs;

// One pass shortly after startup: makes sure the built-in sticker files exist in storage (idempotent). A storage
// outage must never stop the host, so failures are logged and the next restart tries again.
public class StickerSeedHostedService(IServiceScopeFactory scopeFactory, ILogger<StickerSeedHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            await using var scope = scopeFactory.CreateAsyncScope();
            var written = await scope.ServiceProvider.GetRequiredService<IStickersService>().SeedAsync(stoppingToken);
            logger.LogInformation("Sticker seed finished: {Written} file(s) written", written);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Sticker seed failed; built-in stickers may be missing until the next start");
        }
    }
}
