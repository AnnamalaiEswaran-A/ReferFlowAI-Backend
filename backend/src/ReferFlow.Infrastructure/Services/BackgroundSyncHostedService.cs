using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Infrastructure.Services;

public class BackgroundJobScheduler : IBackgroundJobScheduler
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BackgroundJobScheduler> _logger;

    public BackgroundJobScheduler(IServiceScopeFactory scopeFactory, ILogger<BackgroundJobScheduler> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public void EnqueueEmailSync(Guid emailAccountId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<IEmailSynchronizationService>();
                await sync.SyncAccountAsync(emailAccountId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Queued email sync failed for {AccountId}", emailAccountId);
            }
        });
    }

    public void ScheduleEmailSync(Guid emailAccountId, TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay);
                using var scope = _scopeFactory.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<IEmailSynchronizationService>();
                await sync.SyncAccountAsync(emailAccountId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scheduled post-send email sync failed for {AccountId}", emailAccountId);
            }
        });
    }
}

public class PeriodicSyncHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<PeriodicSyncHostedService> _logger;

    public PeriodicSyncHostedService(IServiceScopeFactory scopeFactory, IConfiguration config, ILogger<PeriodicSyncHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial short delay so app finishes booting cleanly
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        var intervalSec = int.TryParse(_config["Gmail:FallbackSyncIntervalSeconds"], out var sec) && sec >= 15 ? sec : 45;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<IEmailSynchronizationService>();
                await sync.SyncAllActiveAccountsAsync(stoppingToken);

                var followUps = scope.ServiceProvider.GetRequiredService<IFollowUpService>();
                await followUps.CheckAndNotifyDueFollowUpsAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Periodic background sync tick encountered an error.");
            }

            await Task.Delay(TimeSpan.FromSeconds(intervalSec), stoppingToken);
        }
    }
}
