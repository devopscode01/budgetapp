using BudgetApp.Options;
using Microsoft.Extensions.Options;

namespace BudgetApp.Services;

/// <summary>
/// Periodically syncs connected Plaid bank items whose last sync is older than <see cref="PlaidOptions.SyncIntervalHours"/> (default: 24h).
/// </summary>
public sealed class PlaidSyncBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<PlaidOptions> options,
    ILogger<PlaidSyncBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opt = options.Value;
        if (!opt.EnableBackgroundSync || !opt.IsConfigured)
        {
            logger.LogInformation("Plaid daily background sync is inactive (configured={Configured}, enabled={Enabled}).",
                opt.IsConfigured, opt.EnableBackgroundSync);
            return;
        }

        // Wait briefly after startup so migrations and web startup complete cleanly.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Check once an hour; SyncDueItemsAsync only calls Plaid for items past their SyncIntervalHours (24h) window.
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var plaid = scope.ServiceProvider.GetRequiredService<PlaidService>();
                var count = await plaid.SyncDueItemsAsync(stoppingToken).ConfigureAwait(false);
                if (count > 0)
                    logger.LogInformation("Plaid daily background sync completed for {Count} bank connection(s).", count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error during Plaid background sync.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
