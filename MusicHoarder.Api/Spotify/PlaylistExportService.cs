using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;

namespace MusicHoarder.Api.Spotify;

/// <summary>Outcome of a single export run, surfaced to the manual trigger / logs.</summary>
public sealed record PlaylistExportResult(
    bool Ran,
    int PlaylistsWritten,
    int TotalTracks,
    int MatchedTracks,
    IReadOnlyList<ExportedPlaylistSummary> Playlists);

public sealed record ExportedPlaylistSummary(
    string Kind,
    string Name,
    string FilePath,
    int SpotifyTrackTotal,
    int MatchedTrackCount);

public interface IPlaylistExportService
{
    /// <summary>
    /// Mirrors the owner's <b>subscribed</b> Spotify collections (Liked Songs and/or specific
    /// playlists) to <c>.m3u8</c> files in the destination library. Export is opt-in: only collections
    /// the owner has subscribed (an <see cref="ExportedPlaylist"/> row exists) are written — nothing is
    /// synced by default. Returns <c>Ran=false</c> if another run is already in progress.
    /// </summary>
    Task<PlaylistExportResult> RunExportAsync(CancellationToken ct = default);

    /// <summary>
    /// Subscribes a Spotify collection so it is mirrored on the next export run. Idempotent: re-subscribing
    /// just refreshes the stored name. Does not write the file itself — call <see cref="RunExportAsync"/>
    /// afterwards (the endpoint kicks that off the request path).
    /// </summary>
    Task<ExportedPlaylist> SubscribeAsync(
        ExportedPlaylistKind kind, string? spotifyPlaylistId, string name, CancellationToken ct = default);

    /// <summary>
    /// Unsubscribes a collection: deletes its <c>.m3u8</c> file and the subscription row. Returns
    /// <c>false</c> if no such subscription exists for the owner.
    /// </summary>
    Task<bool> UnsubscribeAsync(int id, CancellationToken ct = default);
}

public sealed class PlaylistExportService(
    ISpotifyApiService spotifyApi,
    ISpotifyLibraryComparisonService comparison,
    IServiceScopeFactory scopeFactory,
    IOwnerLookupService ownerLookup,
    IM3uPlaylistWriter writer,
    IOptions<MusicEnricherOptions> options,
    ILogger<PlaylistExportService> logger) : IPlaylistExportService
{
    // Serialize export runs: the periodic background tick, the manual regenerate button and a
    // subscribe-triggered run must never write the same files concurrently.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<PlaylistExportResult> RunExportAsync(CancellationToken ct = default)
    {
        if (!await Gate.WaitAsync(0, ct))
        {
            logger.LogInformation("Playlist export already running; skipping this trigger");
            return new PlaylistExportResult(false, 0, 0, 0, []);
        }

        try
        {
            return await RunExportCoreAsync(ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<PlaylistExportResult> RunExportCoreAsync(CancellationToken ct)
    {
        var playlistsDir = ResolvePlaylistsDir();
        if (playlistsDir is null)
        {
            logger.LogWarning("Playlist export skipped: no destination directory configured");
            return new PlaylistExportResult(true, 0, 0, 0, []);
        }

        // Opt-in: only collections the owner has subscribed are exported. No subscriptions → no-op.
        var subscriptions = await LoadSubscriptionsAsync(ct);
        if (subscriptions.Count == 0)
        {
            logger.LogInformation("Playlist export: no subscribed collections — nothing to export");
            return new PlaylistExportResult(true, 0, 0, 0, []);
        }

        // Live playlist snapshot drives rename + deletion detection, but only matters if a playlist (not
        // just Liked Songs) is subscribed — skip the call otherwise.
        Dictionary<string, SpotifyPlaylistItem>? liveById = null;
        if (subscriptions.Any(s => s.Kind == ExportedPlaylistKind.Playlist))
        {
            var live = await spotifyApi.GetPlaylistsAsync(ct);
            liveById = live.Items
                .GroupBy(p => p.SpotifyId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }

        // Phase 1 (unlocked): fetch Spotify pages and resolve local library matches so interactive
        // playlist mutations and local library exports never stall behind network I/O or matching.
        var prepared = new List<PreparedCollection>();
        var confirmedMissing = new List<Subscription>();
        TrackIndex? trackIndex = null;

        foreach (var sub in subscriptions)
        {
            ct.ThrowIfCancellationRequested();

            string name;
            if (sub.Kind == ExportedPlaylistKind.Playlist)
            {
                if (liveById is not null && liveById.TryGetValue(sub.SpotifyPlaylistId ?? string.Empty, out var live))
                {
                    name = live.Name;
                }
                else
                {
                    // Missing from /me/playlists. That list alone is not proof the playlist is gone
                    // (another Spotify account connected, a short answer), and dropping deletes the
                    // subscription and its file, so ask Spotify about this playlist directly.
                    var confirmation = await ConfirmPlaylistAsync(sub, ct);
                    if (confirmation.Status == PlaylistConfirmationStatus.NotFound)
                    {
                        confirmedMissing.Add(sub);
                        continue;
                    }
                    if (confirmation.Status != PlaylistConfirmationStatus.Found || confirmation.Playlist is null)
                        continue;
                    name = confirmation.Playlist.Name;
                }
            }
            else
            {
                name = "Liked Songs";
            }

            IReadOnlyList<SpotifyTrackItem> tracks;
            try
            {
                tracks = await FetchTracksAsync(sub.Kind, sub.SpotifyPlaylistId, ct);
            }
            catch (HttpRequestException ex)
            {
                // One collection Spotify won't serve must not stop the rest from refreshing. Its
                // current file stays as it is until a later run can read it.
                logger.LogWarning(ex, "Could not read tracks for {Name}; keeping its current file", name);
                continue;
            }

            if (tracks.Count > 0)
                trackIndex ??= await comparison.LoadTrackIndexAsync(ct);

            var entries = await ResolveEntriesAsync(tracks, trackIndex, ct);
            prepared.Add(new PreparedCollection(sub.Id, sub.Kind, sub.SpotifyPlaylistId, name, tracks.Count, entries));
        }

        // Phase 2 (locked): commit removals, filename deduplication, .m3u8 writes, and row updates
        // while holding PlaylistFolder.Lock so shared folder mutations never interleave.
        return await CommitPreparedAsync(playlistsDir, prepared, confirmedMissing, ct);
    }

    private async Task<PlaylistExportResult> CommitPreparedAsync(
        string playlistsDir,
        IReadOnlyList<PreparedCollection> prepared,
        IReadOnlyList<Subscription> confirmedMissing,
        CancellationToken ct)
    {
        if (prepared.Count == 0 && confirmedMissing.Count == 0)
        {
            logger.LogInformation("Playlist export finished: 0 playlists, 0/0 tracks written");
            return new PlaylistExportResult(true, 0, 0, 0, []);
        }

        var summaries = new List<ExportedPlaylistSummary>();
        var totalTracks = 0;
        var matchedTracks = 0;

        // The playlists folder is shared with MusicHoarder's own playlists; see PlaylistFolder.
        await PlaylistFolder.Lock.WaitAsync(ct);
        try
        {
            var usedFileNames = await LoadLibraryPlaylistFileNamesAsync(ct);
            // A collection this run could not read keeps its file, so no other may take its name.
            usedFileNames.UnionWith(await LoadOtherExportFileNamesAsync(
                [.. prepared.Select(c => c.SubscriptionId), .. confirmedMissing.Select(m => m.Id)], ct));

            foreach (var missing in confirmedMissing)
            {
                ct.ThrowIfCancellationRequested();
                if (await UnsubscribeLockedAsync(missing.Id, playlistsDir, ct))
                {
                    logger.LogWarning(
                        "Removed subscription for playlist Spotify reports as not found: {Name} ({PlaylistId})",
                        missing.Name, missing.SpotifyPlaylistId);
                }
            }

            if (prepared.Count > 0)
            {
                // Re-check active subscriptions inside the lock: a collection unsubscribed during
                // unlocked preparation must not recreate its row or leave an orphaned .m3u8 on disk.
                var activeSubscriptionIds = await LoadActiveSubscriptionIdsAsync(ct);

                // Old files go last and only when nothing was written there: names can move between collections.
                var written = new HashSet<string>(StringComparer.Ordinal);
                var replaced = new List<string>();
                try
                {
                    foreach (var collection in prepared)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!activeSubscriptionIds.Contains(collection.SubscriptionId))
                        {
                            logger.LogInformation(
                                "Skipping export for {Name} ({SubscriptionId}): unsubscribed during preparation",
                                collection.Name, collection.SubscriptionId);
                            continue;
                        }

                        var (total, matched, summary) = await CommitCollectionAsync(collection, playlistsDir, usedFileNames, replaced, ct);
                        written.Add(summary.FilePath);
                        totalTracks += total;
                        matchedTracks += matched;
                        summaries.Add(summary);
                    }
                }
                finally
                {
                    foreach (var path in replaced.Where(path => !written.Contains(path)))
                        PlaylistFolder.TryDelete(path, playlistsDir, logger);
                }
            }
        }
        finally
        {
            PlaylistFolder.Lock.Release();
        }

        logger.LogInformation(
            "Playlist export finished: {Playlists} playlists, {Matched}/{Total} tracks written",
            summaries.Count, matchedTracks, totalTracks);

        return new PlaylistExportResult(true, summaries.Count, totalTracks, matchedTracks, summaries);
    }

    public async Task<ExportedPlaylist> SubscribeAsync(
        ExportedPlaylistKind kind, string? spotifyPlaylistId, string name, CancellationToken ct = default)
    {
        // Liked Songs is a singleton keyed by a null playlist id; a playlist needs its Spotify id.
        var normalizedId = kind == ExportedPlaylistKind.LikedSongs ? null : spotifyPlaylistId;
        if (kind == ExportedPlaylistKind.Playlist && string.IsNullOrWhiteSpace(normalizedId))
            throw new ArgumentException("A playlist subscription requires a Spotify playlist id.", nameof(spotifyPlaylistId));

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var now = DateTime.UtcNow;

        var row = await db.ExportedPlaylists
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OwnerUserId == ownerId
                && e.Kind == kind
                && e.SpotifyPlaylistId == normalizedId, ct);

        var resolvedName = string.IsNullOrWhiteSpace(name)
            ? (kind == ExportedPlaylistKind.LikedSongs ? "Liked Songs" : "Playlist")
            : name;

        if (row is null)
        {
            row = new ExportedPlaylist
            {
                OwnerUserId = ownerId,
                Kind = kind,
                SpotifyPlaylistId = normalizedId,
                Name = resolvedName,
                // FilePath / counts stay empty until the first export run writes the .m3u8.
                FilePath = string.Empty,
                UpdatedAtUtc = now,
            };
            db.ExportedPlaylists.Add(row);
        }
        else
        {
            row.Name = resolvedName;
            row.UpdatedAtUtc = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another request subscribed the same collection first.
            db.Entry(row).State = EntityState.Detached;
            row = await db.ExportedPlaylists
                .IgnoreQueryFilters()
                .FirstAsync(e => e.OwnerUserId == ownerId && e.Kind == kind && e.SpotifyPlaylistId == normalizedId, ct);
        }
        return row;
    }

    public async Task<bool> UnsubscribeAsync(int id, CancellationToken ct = default)
    {
        var playlistsDir = ResolvePlaylistsDir();

        await PlaylistFolder.Lock.WaitAsync(ct);
        try
        {
            return await UnsubscribeLockedAsync(id, playlistsDir, ct);
        }
        finally
        {
            PlaylistFolder.Lock.Release();
        }
    }

    private async Task<bool> UnsubscribeLockedAsync(int id, string? playlistsDir, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;

        var row = await db.ExportedPlaylists
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.Id == id && e.OwnerUserId == ownerId, ct);
        if (row is null)
            return false;

        if (playlistsDir is not null)
            PlaylistFolder.TryDelete(row.FilePath, playlistsDir, logger);
        db.ExportedPlaylists.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private sealed record Subscription(int Id, ExportedPlaylistKind Kind, string? SpotifyPlaylistId, string Name);

    private enum PlaylistConfirmationStatus
    {
        Found,
        NotFound,
        TransientFailure,
    }

    private readonly record struct PlaylistConfirmation(
        PlaylistConfirmationStatus Status,
        SpotifyPlaylistItem? Playlist);

    /// <summary>
    /// Looks up a subscribed playlist that <c>/me/playlists</c> did not list. Returns <see cref="PlaylistConfirmationStatus.Found"/>
    /// when Spotify still serves it, <see cref="PlaylistConfirmationStatus.NotFound"/> only on Spotify's
    /// definite "not found" (a 404) so the commit phase drops the subscription and file, and
    /// <see cref="PlaylistConfirmationStatus.TransientFailure"/> on any other failure so it is kept as-is.
    /// </summary>
    private async Task<PlaylistConfirmation> ConfirmPlaylistAsync(Subscription sub, CancellationToken ct)
    {
        SpotifyPlaylistLookupResult lookup;
        try
        {
            lookup = await spotifyApi.GetPlaylistAsync(sub.SpotifyPlaylistId ?? string.Empty, ct);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex,
                "Could not confirm subscribed playlist {Name} ({PlaylistId}); keeping it and skipping this run",
                sub.Name, sub.SpotifyPlaylistId);
            return new PlaylistConfirmation(PlaylistConfirmationStatus.TransientFailure, null);
        }

        if (lookup.Found && lookup.Playlist is not null)
        {
            logger.LogInformation(
                "Subscribed playlist {Name} ({PlaylistId}) is not in /me/playlists but still exists; keeping it",
                sub.Name, sub.SpotifyPlaylistId);
            return new PlaylistConfirmation(PlaylistConfirmationStatus.Found, lookup.Playlist);
        }

        return new PlaylistConfirmation(PlaylistConfirmationStatus.NotFound, null);
    }

    /// <summary>The file names MusicHoarder's own playlists hold in the shared folder, so this run never takes one.</summary>
    private async Task<HashSet<string>> LoadLibraryPlaylistFileNamesAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var paths = await db.Playlists
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => p.OwnerUserId == ownerId && p.ExportFilePath != null)
            .Select(p => p.ExportFilePath!)
            .ToListAsync(ct);
        return new HashSet<string>(paths.Select(Path.GetFileName).OfType<string>(), StringComparer.OrdinalIgnoreCase);
    }

    private async Task<List<string>> LoadOtherExportFileNamesAsync(List<int> subscriptionIds, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var paths = await db.ExportedPlaylists
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => e.OwnerUserId == ownerId && !subscriptionIds.Contains(e.Id))
            .Select(e => e.FilePath)
            .ToListAsync(ct);
        return paths.Select(Path.GetFileName).Where(name => !string.IsNullOrEmpty(name)).ToList()!;
    }

    private async Task<HashSet<int>> LoadActiveSubscriptionIdsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;

        var ids = await db.ExportedPlaylists
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => e.OwnerUserId == ownerId)
            .Select(e => e.Id)
            .ToListAsync(ct);

        return ids.ToHashSet();
    }

    private async Task<List<Subscription>> LoadSubscriptionsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;

        return await db.ExportedPlaylists
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => e.OwnerUserId == ownerId)
            // Liked Songs (Kind 0) first, then playlists by name — keeps file dedup deterministic.
            .OrderBy(e => e.Kind)
            .ThenBy(e => e.Name)
            .Select(e => new Subscription(e.Id, e.Kind, e.SpotifyPlaylistId, e.Name))
            .ToListAsync(ct);
    }

    private async Task<IReadOnlyList<SpotifyTrackItem>> FetchTracksAsync(
        ExportedPlaylistKind kind, string? spotifyPlaylistId, CancellationToken ct)
    {
        // Liked Songs: Spotify returns /me/tracks newest-first, which is the requested "liked-date
        // descending" order, so no re-sort is needed.
        if (kind == ExportedPlaylistKind.LikedSongs)
            return await PageAllAsync(
                (offset, ct2) => spotifyApi.GetLikedSongsAsync(offset, 50, ct2), r => (r.Items, r.Entries, r.Total), ct);

        return await PageAllAsync(
            (offset, ct2) => spotifyApi.GetPlaylistTracksAsync(spotifyPlaylistId!, offset, 50, ct2),
            r => (r.Items, r.Entries, r.Total), ct);
    }

    private sealed record PreparedCollection(
        int SubscriptionId,
        ExportedPlaylistKind Kind,
        string? SpotifyPlaylistId,
        string Name,
        int SpotifyTrackTotal,
        List<M3uEntry> Entries);

    private async Task<(int Total, int Matched, ExportedPlaylistSummary Summary)> CommitCollectionAsync(
        PreparedCollection collection, string playlistsDir, HashSet<string> usedFileNames, List<string> replaced, CancellationToken ct)
    {
        var fileName = BuildUniqueFileName(collection, usedFileNames);
        var filePath = Path.Combine(playlistsDir, fileName);

        await writer.WriteAsync(filePath, playlistsDir, collection.Entries, ct);
        if (await UpsertRowAsync(collection, filePath, collection.SpotifyTrackTotal, collection.Entries.Count, ct) is { } oldPath)
            replaced.Add(oldPath);

        logger.LogInformation(
            "Exported playlist {Name}: {Matched}/{Total} tracks → {Path}",
            collection.Name, collection.Entries.Count, collection.SpotifyTrackTotal, filePath);

        return (collection.SpotifyTrackTotal, collection.Entries.Count, new ExportedPlaylistSummary(
            collection.Kind.ToString(), collection.Name, filePath, collection.SpotifyTrackTotal, collection.Entries.Count));
    }

    private static async Task<List<SpotifyTrackItem>> PageAllAsync<TResponse>(
        Func<int, CancellationToken, Task<TResponse>> fetchPage,
        Func<TResponse, (IReadOnlyList<SpotifyTrackItem> Items, int Entries, int Total)> select,
        CancellationToken ct)
    {
        var all = new List<SpotifyTrackItem>();
        var offset = 0;
        while (true)
        {
            var page = await fetchPage(offset, ct);
            // By entries: Items leaves out the ones that are no track (a podcast, a removed song).
            var (items, entries, total) = select(page);
            if (entries == 0)
                break;
            all.AddRange(items);
            offset += entries;
            if (offset >= total)
                break;
        }
        return all;
    }

    /// <summary>
    /// Resolves the Spotify tracks (in order) to local built-track playlist entries. Recomputes matches
    /// fresh via the comparison matcher (the cache can be stale as songs get built), keeps only
    /// confident <see cref="ComparisonMatchStatus.InLibrary"/> matches that are actually built.
    /// </summary>
    private async Task<List<M3uEntry>> ResolveEntriesAsync(
        IReadOnlyList<SpotifyTrackItem> tracks,
        TrackIndex? trackIndex,
        CancellationToken ct)
    {
        if (tracks.Count == 0)
            return [];

        var matches = await comparison.UpsertMatchesForTracksAsync(
            tracks, SpotifyLibraryComparisonService.SourcePlaylistExport, trackIndex, ct);

        var matchedSongIds = matches.Values
            .Where(m => string.Equals(m.MatchStatus, nameof(ComparisonMatchStatus.InLibrary), StringComparison.OrdinalIgnoreCase)
                && m.MatchedSongId is > 0)
            .Select(m => m.MatchedSongId!.Value)
            .Distinct()
            .ToList();

        var builtById = await LoadBuiltSongsAsync(matchedSongIds, ct);

        var entries = new List<M3uEntry>();
        foreach (var track in tracks)
        {
            if (string.IsNullOrWhiteSpace(track.SpotifyId))
                continue;
            if (!matches.TryGetValue(track.SpotifyId, out var info))
                continue;
            if (info.MatchedSongId is not > 0
                || !string.Equals(info.MatchStatus, nameof(ComparisonMatchStatus.InLibrary), StringComparison.OrdinalIgnoreCase))
                continue;
            if (!builtById.TryGetValue(info.MatchedSongId.Value, out var song))
                continue;

            entries.Add(new M3uEntry(
                song.DestinationPath,
                string.IsNullOrWhiteSpace(song.Artist) ? track.Artist : song.Artist,
                string.IsNullOrWhiteSpace(song.Title) ? track.Title : song.Title,
                song.DurationSeconds ?? (track.DurationMs > 0 ? track.DurationMs / 1000 : null)));
        }

        return entries;
    }

    private sealed record BuiltSong(int Id, string DestinationPath, string? Artist, string? Title, int? DurationSeconds);

    private async Task<Dictionary<int, BuiltSong>> LoadBuiltSongsAsync(IReadOnlyList<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return [];

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;

        var rows = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId
                && ids.Contains(s.Id)
                && s.DeletedAtUtc == null
                && s.LibraryBuildStatus == LibraryBuildStatus.Done
                && s.DestinationPath != null)
            .Select(s => new BuiltSong(s.Id, s.DestinationPath!, s.Artist, s.Title, s.DurationSeconds))
            .ToListAsync(ct);

        return rows.ToDictionary(r => r.Id);
    }

    /// <summary>Records the export and returns the collection's previous file when it now has another.</summary>
    private async Task<string?> UpsertRowAsync(PreparedCollection collection, string filePath, int total, int matched, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var now = DateTime.UtcNow;

        var row = await db.ExportedPlaylists
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.Id == collection.SubscriptionId && e.OwnerUserId == ownerId, ct);

        if (row is null)
            return null;

        // The collection was renamed on Spotify: same id, new file name.
        var oldPath = string.IsNullOrEmpty(row.FilePath) || string.Equals(row.FilePath, filePath, StringComparison.Ordinal)
            ? null
            : row.FilePath;

        row.Name = collection.Name;
        row.FilePath = filePath;
        row.SpotifyTrackTotal = total;
        row.MatchedTrackCount = matched;
        row.LastGeneratedAtUtc = now;
        row.UpdatedAtUtc = now;

        await db.SaveChangesAsync(ct);
        return oldPath;
    }

    private string? ResolvePlaylistsDir() => PlaylistFolder.Resolve(options.Value);

    private static string BuildUniqueFileName(PreparedCollection collection, HashSet<string> used)
    {
        var baseName = PlaylistFolder.FileStem(
            collection.Name, collection.Kind == ExportedPlaylistKind.LikedSongs ? "Liked Songs" : "Playlist");

        var candidate = baseName;
        // Disambiguate collisions deterministically with a short slice of the Spotify playlist id.
        if (used.Contains(candidate + ".m3u8") && !string.IsNullOrEmpty(collection.SpotifyPlaylistId))
        {
            var slice = collection.SpotifyPlaylistId.Length <= 6
                ? collection.SpotifyPlaylistId
                : collection.SpotifyPlaylistId[..6];
            candidate = $"{baseName} ({slice})";
        }

        var fileName = candidate + ".m3u8";
        var suffix = 2;
        while (!used.Add(fileName))
        {
            fileName = $"{candidate} ({suffix}).m3u8";
            suffix++;
        }
        return fileName;
    }
}
