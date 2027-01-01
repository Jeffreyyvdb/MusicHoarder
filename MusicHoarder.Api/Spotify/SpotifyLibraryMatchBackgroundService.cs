using System.Diagnostics;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Periodically syncs Spotify liked songs against the local library and persists per-track matches (BRINK-69).
/// Turning on "Like songs from Spotify" starts the next sweep at once instead of at the end of the interval.
/// </summary>
public class SpotifyLibraryMatchBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<SpotifyOptions> spotifyOptions,
    IProviderRegistry providerRegistry,
    ILogger<SpotifyLibraryMatchBackgroundService> logger)
    : SpotifyPeriodicBackgroundService(scopeFactory, logger)
{
    // What the last sweep ran with, so a switch turned on while it ran still starts another.
    private bool? _sweptWithAutoLike;

    protected override TimeSpan StartupDelay => TimeSpan.FromSeconds(45);

    protected override string RateLimitLogMessage =>
        "Spotify rate limited during library match sync; will retry on next interval";

    protected override string FailureLogMessage =>
        "Spotify library match background sync failed";

    protected override bool TryGetPeriod(out TimeSpan period)
    {
        var intervalMinutes = Math.Max(0, spotifyOptions.Value.LibraryMatchSyncIntervalMinutes);
        if (intervalMinutes == 0)
        {
            Logger.LogInformation(
                "Spotify library match background sync is disabled (Spotify:LibraryMatchSyncIntervalMinutes = 0)");
            period = default;
            return false;
        }

        period = TimeSpan.FromMinutes(intervalMinutes);
        return true;
    }

    protected override async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (_sweptWithAutoLike is not false)
        {
            await base.DelayAsync(delay, ct);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var change = providerRegistry.ObserveChanges(ProviderCategory.Integrations);
            if (await AutoLikeEnabledAsync(ct))
                return;
            var left = delay - Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
                return;
            await providerRegistry.WaitForChangeOrDelayAsync(ProviderCategory.Integrations, left, ct, change);
            ct.ThrowIfCancellationRequested();
        }
    }

    private Task<bool> AutoLikeEnabledAsync(CancellationToken ct) =>
        providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationSpotifyAutoLike, ct);

    protected override async Task ExecuteScopedAsync(IServiceProvider services, CancellationToken ct)
    {
        _sweptWithAutoLike = await AutoLikeEnabledAsync(ct);
        var comparison = services.GetRequiredService<ISpotifyLibraryComparisonService>();
        await comparison.SyncLikedSongsMatchesAsync(ct);
    }
}
