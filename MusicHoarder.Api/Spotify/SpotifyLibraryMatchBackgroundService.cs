using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Periodically syncs Spotify liked songs against the local library and persists per-track matches (BRINK-69).
/// </summary>
public class SpotifyLibraryMatchBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<SpotifyOptions> spotifyOptions,
    ILogger<SpotifyLibraryMatchBackgroundService> logger)
    : SpotifyPeriodicBackgroundService(scopeFactory, logger)
{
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

    protected override async Task ExecuteScopedAsync(IServiceProvider services, CancellationToken ct)
    {
        var comparison = services.GetRequiredService<ISpotifyLibraryComparisonService>();
        await comparison.SyncLikedSongsMatchesAsync(ct);
    }
}
