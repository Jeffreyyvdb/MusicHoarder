namespace MusicHoarder.Api.Scrobbling;

/// <summary>
/// Plain hosted background worker for outbound scrobble delivery and best-effort Now Playing
/// updates, modeled on <see cref="Navidrome.NavidromeLikeSyncBackgroundService"/>. Never holds or
/// waits on pipeline locks and never blocks playback endpoints.
/// </summary>
public sealed class ScrobbleDeliveryBackgroundService(
    IServiceScopeFactory scopeFactory,
    ScrobbleWakeSignal signal,
    ILogger<ScrobbleDeliveryBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.WhenAll(RunOutboxLoopAsync(stoppingToken), RunNowPlayingLoopAsync(stoppingToken));
    }

    private async Task RunOutboxLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<ScrobbleOutboxProcessor>();
                processed = await processor.ProcessDueBatchAsync(DateTime.UtcNow, ScrobbleOutboxProcessor.DefaultBatchSize, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scrobble outbox sweep failed");
            }

            // If we filled a full batch, loop immediately to drain the backlog.
            if (processed >= ScrobbleOutboxProcessor.DefaultBatchSize)
                continue;

            try
            {
                await signal.WaitForWakeOrDelayAsync(SweepInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunNowPlayingLoopAsync(CancellationToken ct)
    {
        await foreach (var item in signal.NowPlayingReader.ReadAllAsync(ct))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<ScrobbleOutboxProcessor>();
                await processor.ProcessNowPlayingAsync(item, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scrobble Now Playing dispatch failed for user {UserId}", item.UserId);
            }
        }
    }
}
