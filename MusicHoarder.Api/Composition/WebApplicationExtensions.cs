using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings.Instance;

namespace MusicHoarder.Api.Composition;

public static class WebApplicationExtensions
{
    /// <summary>
    /// Applies pending EF Core migrations on startup. For single-instance homelab deployments this is safe.
    /// </summary>
    public static async Task ApplyPendingMigrationsAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        // A migration that backfills a column rewrites every song row in one statement, and the
        // default 30 seconds would abort it, and with it the start, on a slow or busy disk.
        dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await dbContext.Database.MigrateAsync();

        var backfilledSongs = await SongNormalizedAlbumKeysBackfill.BackfillAsync(dbContext);
        if (backfilledSongs > 0)
            app.Logger.LogInformation("Backfilled normalized album keys for {Count} songs", backfilledSongs);

        var protectedRows = await LegacySecretColumns.ProtectAsync(
            scope.ServiceProvider.GetRequiredService<DbContextOptions<MusicHoarderDbContext>>(),
            scope.ServiceProvider.GetRequiredService<ICurrentUserAccessor>(),
            scope.ServiceProvider.GetRequiredService<ISecretColumnProtector>());
        if (protectedRows > 0)
            app.Logger.LogInformation("Encrypted the credential columns of {Count} Spotify settings rows", protectedRows);
    }

    /// <summary>
    /// Runs <see cref="StoredGenreCleanup"/>. After the instance settings, which decide whether built files
    /// are re-tagged. A failure is logged and retried at the next start: wrong genres are no reason to stay down.
    /// </summary>
    public static async Task CleanStoredGenresAsync(this WebApplication app)
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>().CurrentValue;
            var result = await StoredGenreCleanup.RunAsync(
                scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>(),
                LyricsProbeShiftRepair.RetagsBuiltFiles(options));
            if (result.RemovedLabels.Count > 0)
                app.Logger.LogInformation(
                    "Removed {LabelCount} labels that are no genre from {Songs} songs, {Plays} plays and {Skips} skips: {Labels}",
                    result.RemovedLabels.Count, result.Songs, result.Plays, result.Skips, string.Join("; ", result.RemovedLabels));
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Cleaning the stored genres failed; the next start tries again");
        }
    }

    /// <summary>
    /// Publishes the saved instance settings. After the migrations (the table may not exist before)
    /// and before the first options read, so every reader starts from the same values.
    /// </summary>
    public static Task LoadInstanceSettingsAsync(this WebApplication app) =>
        app.Services.GetRequiredService<InstanceSettingsStore>().LoadAsync();

    public static WebApplication MapMusicHoarderEndpoints(this WebApplication app)
    {
        app.MapVersionEndpoints();
        app.MapEnrichmentEndpoints();
        app.MapDashboardEndpoints();
        app.MapStorageEndpoints();
        app.MapRunsEndpoints();
        app.MapHistoryEndpoints();
        app.MapBackgroundWorkEndpoints();
        app.MapListeningEndpoints();
        app.MapScrobblingEndpoints();
        app.MapSongsEndpoints();
        app.MapMusicVideoEndpoints();
        app.MapDuplicatesEndpoints();
        app.MapArtistDedupEndpoints();
        app.MapAlbumDedupEndpoints();
        app.MapInboxCountsEndpoints();
        app.MapDedupActionsEndpoints();
        app.MapSharesEndpoints();
        app.MapFriendsEndpoints();
        app.MapInviteEndpoints();
        app.MapAlbumsEndpoints();
        app.MapRadioEndpoints();
        app.MapPlaybackEndpoints();
        app.MapChatEndpoints();
        app.MapPushEndpoints();
        app.MapArtistsEndpoints();
        app.MapArtistDiscographyEndpoints();
        app.MapSongReportsEndpoints();
        app.MapQualityEndpoints();
        app.MapAlbumQualityEndpoints();
        app.MapQualityTrialEndpoints();
        app.MapCleanEditEndpoints();
        app.MapSnapshotsEndpoints();
        app.MapSpotifyEndpoints();
        app.MapWishlistEndpoints();
        app.MapDiscoverEndpoints();
        app.MapImportEndpoints();
        app.MapCatalogEndpoints();
        app.MapSyncEndpoints();
        app.MapSoulseekEndpoints();
        app.MapPlaylistSyncEndpoints();
        app.MapPlaylistsEndpoints();
        app.MapSettingsEndpoints();
        app.MapInstanceSettingsEndpoints();
        app.MapYouTubeCookieEndpoints();
        app.MapAuthEndpoints();
        app.MapWebAuthnEndpoints();
        app.MapDebugEndpoints();
        return app;
    }
}
