using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Navidrome;

/// <summary>
/// Drives the two-way like sync: a periodic full reconcile sweep (both directions) plus a worker that
/// drains <see cref="NavidromeLikeSyncChannel"/> for near-immediate MH → Navidrome pushes after a
/// toggle. A plain hosted service, not a JobManager step — like sync is a light background side-effect
/// that must never hold or wait on the one-job-at-a-time pipeline locks. Entirely inert unless
/// credentials are configured and the <c>integration:navidrome</c> provider module is enabled.
/// </summary>
public sealed class NavidromeLikeSyncBackgroundService(
    IServiceScopeFactory scopeFactory,
    NavidromeLikeSyncChannel channel,
    IOptionsMonitor<NavidromeOptions> options,
    ILogger<NavidromeLikeSyncBackgroundService> logger,
    IProviderRegistry? providerRegistry = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.WhenAll(RunSweepLoopAsync(stoppingToken), RunWorkerAsync(stoppingToken));
    }

    private async Task<bool> IsActiveAsync(CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (providerRegistry is null)
            return opts.IsConfigured;
        return opts.HasConnection
            && await providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationNavidrome, ct);
    }

    private async Task RunSweepLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var observedChange = providerRegistry?.ObserveChanges(ProviderCategory.Integrations);
            try
            {
                if (await IsActiveAsync(ct))
                {
                    using var scope = scopeFactory.CreateScope();
                    var reconciler = scope.ServiceProvider.GetRequiredService<NavidromeLikeReconciler>();
                    await reconciler.ReconcileAllAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Navidrome like reconcile sweep failed");
            }

            var delay = TimeSpan.FromSeconds(options.CurrentValue.ReconcileIntervalSeconds);
            if (providerRegistry is not null)
            {
                if (!await providerRegistry.WaitForChangeOrDelayAsync(ProviderCategory.Integrations, delay, ct, observedChange))
                    return;
            }
            else
            {
                try
                {
                    await Task.Delay(delay, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RunWorkerAsync(CancellationToken ct)
    {
        await foreach (var songId in channel.Reader.ReadAllAsync(ct))
        {
            try
            {
                if (!await IsActiveAsync(ct))
                    continue; // config or runtime module toggle may flip at runtime; drain quietly when off

                // First, so a like toggled again while this push is on its way is queued again.
                channel.MarkProcessed(songId);
                using var scope = scopeFactory.CreateScope();
                var reconciler = scope.ServiceProvider.GetRequiredService<NavidromeLikeReconciler>();
                await reconciler.PushSongAsync(songId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Navidrome like push failed for song {SongId}", songId);
            }
        }
    }
}
