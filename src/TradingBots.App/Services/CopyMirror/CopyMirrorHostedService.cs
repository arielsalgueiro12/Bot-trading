namespace TradingBots.App.Services.CopyMirror;

public sealed class CopyMirrorHostedService(
    ICopyMirrorService mirrorService,
    IServiceScopeFactory scopeFactory,
    ILogger<CopyMirrorHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CopyMirror hosted service started.");
        try
        {
            await mirrorService.RestorePersistedSessionsAsync(stoppingToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CopyMirror restore on startup failed");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delayMs = mirrorService.GetRecommendedDelayMs();

            try
            {
                if (mirrorService.HasWorkToPoll())
                {
                    using var scope = scopeFactory.CreateScope();
                    var status = mirrorService.GetStatus();
                    if (status.ActiveCount > 0)
                    {
                        await mirrorService.PollOnceAsync(scope.ServiceProvider, stoppingToken);
                        await mirrorService.TryAutoCloseExpiredAsync(scope.ServiceProvider, stoppingToken);
                    }

                    // Watchlist: scorea ops del lead en paper (sin ejecutar).
                    await mirrorService.PollWatchlistShadowsAsync(stoppingToken);
                    delayMs = mirrorService.GetRecommendedDelayMs();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "CopyMirror cycle error");
                delayMs = Math.Min(45_000, Math.Max(delayMs, 8_000));
            }

            try
            {
                await Task.Delay(delayMs, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
