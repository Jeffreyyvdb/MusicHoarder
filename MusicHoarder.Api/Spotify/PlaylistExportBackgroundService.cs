using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Periodically mirrors the owner's Spotify Liked Songs + playlists to on-disk <c>.m3u8</c> files
/// (see <see cref="IPlaylistExportService"/>). Picks up newly-built tracks each run, so a playlist's
/// coverage grows as more of its tracks land in the library.
/// </summary>
public class PlaylistExportBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<MusicEnricherOptions> options,
    ILogger<PlaylistExportBackgroundService> logger)
    : SpotifyPeriodicBackgroundService(scopeFactory, logger)
{
    // Stagger after boot so the first run doesn't collide with startup migrations / warm-up.
    protected override TimeSpan StartupDelay => TimeSpan.FromSeconds(60);

    protected override string RateLimitLogMessage =>
        "Spotify rate limited during playlist export; will retry on next interval";

    protected override string FailureLogMessage =>
        "Playlist export background run failed";

    protected override bool TryGetPeriod(out TimeSpan period)
    {
        var opts = options.Value;
        if (!opts.EnablePlaylistExport)
        {
            Logger.LogInformation("Playlist export is disabled (MusicEnricher:EnablePlaylistExport = false)");
            period = default;
            return false;
        }

        var intervalMinutes = Math.Max(0, opts.PlaylistExportIntervalMinutes);
        if (intervalMinutes == 0)
        {
            Logger.LogInformation("Playlist export background run is disabled (MusicEnricher:PlaylistExportIntervalMinutes = 0)");
            period = default;
            return false;
        }

        period = TimeSpan.FromMinutes(intervalMinutes);
        return true;
    }

    protected override async Task ExecuteScopedAsync(IServiceProvider services, CancellationToken ct)
    {
        var export = services.GetRequiredService<IPlaylistExportService>();
        await export.RunExportAsync(ct);
    }
}
