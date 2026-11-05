using BusinessOS.Application.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.BackgroundJobs;

// Inbound mail polling (Gmail / Outlook). OFF unless EMAIL_SYNC_ENABLED=true so a deployment without Google/Microsoft
// OAuth set up (or a laptop) never makes pointless calls; POST /email/sync runs the same code on demand.
public class EmailSyncHostedService(IServiceScopeFactory scopeFactory, ILogger<EmailSyncHostedService> logger) : PeriodicBackgroundService(scopeFactory, logger)
{
    protected override string JobName => "Inbound email sync";

    protected override TimeSpan Interval => TimeSpan.FromMinutes(2);

    protected override bool RunOnStartup => true;

    protected override async Task RunTickAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!services.GetRequiredService<IConfiguration>().GetValue<bool>("EMAIL_SYNC_ENABLED"))
        {
            return;
        }

        await services.GetRequiredService<IEmailSyncService>().SyncAllAsync(cancellationToken);
    }
}
