using MatDock.Core.Backups;

namespace MatDock.Web.Infrastructure;

/// <summary>Settles what an interrupted backup or restore left open: at the start, then every minute for what a host or target did not answer to.</summary>
public sealed class BackupRecoveryService(IServiceScopeFactory scopes, ILogger<BackupRecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BackupRecovery>().SettleAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Settling interrupted backups failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
