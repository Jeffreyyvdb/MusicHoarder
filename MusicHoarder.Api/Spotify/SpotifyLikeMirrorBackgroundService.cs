using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// What the like endpoints call after a like or unlike of the owner's own song. They never talk to Spotify:
/// the one sweep loop in <see cref="SpotifyLikeMirrorBackgroundService"/> does.
/// </summary>
public interface ISpotifyLikeMirrorTrigger
{
    void Wake(Guid ownerUserId);
}

/// <summary>
/// Runs <see cref="SpotifyLikeMirrorReconciler"/> on an interval and shortly after a wake. Sweeps never
/// overlap, and wakes that arrive close together (a quick unlike and like) coalesce into one sweep.
/// </summary>
public sealed class SpotifyLikeMirrorBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<SpotifyOptions> options,
    ILogger<SpotifyLikeMirrorBackgroundService> logger) : BackgroundService, ISpotifyLikeMirrorTrigger
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _wakes = new(0);

    public void Wake(Guid ownerUserId)
    {
        if (LibraryOwner.Owns(ownerUserId))
            _wakes.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            var sweepNow = options.CurrentValue.LikeMirrorIntervalMinutes > 0;
            while (true)
            {
                if (!sweepNow)
                {
                    var minutes = options.CurrentValue.LikeMirrorIntervalMinutes;
                    var wait = minutes > 0 ? TimeSpan.FromMinutes(minutes) : Timeout.InfiniteTimeSpan;
                    if (await _wakes.WaitAsync(wait, stoppingToken))
                        while (await _wakes.WaitAsync(Debounce, stoppingToken)) { }
                }
                sweepNow = false;

                await SweepAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<SpotifyLikeMirrorReconciler>().ReconcileAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Spotify like mirror sweep failed");
        }
    }
}
