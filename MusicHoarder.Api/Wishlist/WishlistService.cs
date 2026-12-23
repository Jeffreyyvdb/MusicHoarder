using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Wishlist;

/// <summary>
/// Result of registering a source / running a sync: how many new wishlist items were added, and how
/// many new tracks were left for a later sync because the owner's request quota was full.
/// </summary>
public record WishlistSyncResult(int SourceId, int Added, int AlreadyPresent, int LeftOut = 0);

public interface IWishlistService
{
    /// <summary>
    /// Creates (or updates) a wishlist source for the owner and snapshots its current tracks
    /// into Pending wishlist items now. Snapshotting a large library is long-running — prefer
    /// <see cref="CreateOrUpdateSourceAsync"/> + a background <see cref="SyncSourceAsync"/> off the request path.
    /// </summary>
    Task<WishlistSyncResult> AddSourceAsync(
        Guid ownerId, WishlistSourceType type, string? playlistId, bool autoSync, CancellationToken ct);

    /// <summary>
    /// Creates or updates just the source row (fast: one optional metadata lookup, no track
    /// snapshot) and returns it. Callers then run <see cref="SyncSourceAsync"/> in the background.
    /// </summary>
    Task<WishlistSource> CreateOrUpdateSourceAsync(
        Guid ownerId, WishlistSourceType type, string? playlistId, bool autoSync, CancellationToken ct);

    /// <summary>
    /// Pages the source's current tracks and appends any not already on the owner's wishlist as
    /// Pending items (deduped by the owner's Spotify/Deezer track ids, or YouTube video ids). Updates
    /// <see cref="WishlistSource.LastSyncedAtUtc"/>. Adds no more than the owner's request quota has room
    /// for (<see cref="MemberQuotas"/>); a sync cut short never records the source as unchanged, and
    /// marks it <see cref="WishlistSource.CutShortByQuota"/> so the periodic sync adds the rest.
    /// </summary>
    /// <param name="maxPages">
    /// When set, stop after this many Spotify pages (50 tracks each) instead of paging the whole source.
    /// Used by the fast Liked-Songs poll, which only needs the newest-first first page(s). Null = full sweep.
    /// Ignored for Deezer and YouTube sources (those playlists are always read to completion).
    /// </param>
    Task<WishlistSyncResult> SyncSourceAsync(
        Guid ownerId, WishlistSource source, CancellationToken ct, int? maxPages = null,
        Func<int, CancellationToken, Task>? onBatchPersisted = null);
}

public class WishlistService(
    MusicHoarderDbContext db,
    ISpotifyApiService spotifyApi,
    IDeezerCatalogService deezer,
    ISpotifyPlaylistArchive spotifyArchive,
    ISpotifyIsrcResolver isrcResolver,
    IYouTubePlaylistReader youTubePlaylists,
    IYouTubeMetadataResolver youTubeVideos,
    IOptions<MusicEnricherOptions> options,
    ILogger<WishlistService> logger,
    IProviderRegistry? providerRegistry = null) : IWishlistService
{
    private const int Page = 50;
    internal const int DeezerChunkSize = 25;
    internal const int DeezerMaxConcurrency = 4;
    internal const int YouTubeChunkSize = 10;
    internal const int YouTubeMaxConcurrency = 3;

    public async Task<WishlistSyncResult> AddSourceAsync(
        Guid ownerId, WishlistSourceType type, string? playlistId, bool autoSync, CancellationToken ct)
    {
        var source = await CreateOrUpdateSourceAsync(ownerId, type, playlistId, autoSync, ct);
        return await SyncSourceAsync(ownerId, source, ct);
    }

    public async Task<WishlistSource> CreateOrUpdateSourceAsync(
        Guid ownerId, WishlistSourceType type, string? playlistId, bool autoSync, CancellationToken ct)
    {
        if (!LibraryOwner.Owns(ownerId) && MemberRequests.ReadsTheLibraryOwnersSpotify(type))
            throw new InvalidOperationException("Live Spotify sources are only available to the library owner.");
        if (type == WishlistSourceType.Playlist && string.IsNullOrWhiteSpace(playlistId))
            throw new InvalidOperationException("A playlistId is required for a playlist source.");
        if (type == WishlistSourceType.SpotifyArchivePlaylist && !ArchiveFormat.IsSpotifyId(playlistId))
            throw new InvalidOperationException("A valid Spotify playlist id is required for an archived Spotify playlist source.");
        if (type == WishlistSourceType.DeezerPlaylist && string.IsNullOrWhiteSpace(playlistId))
            throw new InvalidOperationException("A deezerPlaylistId is required for a Deezer playlist source.");
        if (type == WishlistSourceType.YouTubePlaylist && string.IsNullOrWhiteSpace(playlistId))
            throw new InvalidOperationException("A youTubePlaylistId is required for a YouTube playlist source.");
        if (type == WishlistSourceType.YouTubePlaylist && !LibraryOwner.Owns(ownerId)
            && !MemberRequests.MayReadYouTubeList(playlistId?.Trim()))
            throw new InvalidOperationException("That YouTube list is tied to an account and cannot be added.");

        // The single provider playlist id lands in exactly one of the typed columns (matches the unique
        // indexes: Spotify playlists key on SpotifyPlaylistId, Deezer on DeezerPlaylistId, YouTube on
        // YouTubePlaylistId).
        var spotifyPlaylistId = type is WishlistSourceType.Playlist or WishlistSourceType.SpotifyArchivePlaylist ? playlistId : null;
        var deezerPlaylistId = type == WishlistSourceType.DeezerPlaylist ? playlistId : null;
        var youTubePlaylistId = type == WishlistSourceType.YouTubePlaylist ? playlistId?.Trim() : null;

        var (name, imageUrl) = await ResolveSourceMetadataAsync(ownerId, type, playlistId, ct);

        var holder = await QuotaHolder.OfAsync(db, ownerId, ct);
        using var admission = await MemberQuotas.AdmitSourcesAsync(db, options.Value, holder, ct);
        var source = await db.WishlistSources
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId
                && s.SourceType == type
                && s.SpotifyPlaylistId == spotifyPlaylistId
                && s.DeezerPlaylistId == deezerPlaylistId
                && s.YouTubePlaylistId == youTubePlaylistId, ct);

        if (source is null)
        {
            if (admission.Room.IsFull)
                throw new SourceQuotaExceededException(admission.Room);
            source = new WishlistSource
            {
                OwnerUserId = ownerId,
                SourceType = type,
                SpotifyPlaylistId = spotifyPlaylistId,
                DeezerPlaylistId = deezerPlaylistId,
                YouTubePlaylistId = youTubePlaylistId,
                Name = name,
                ImageUrl = imageUrl,
                AutoSync = autoSync,
                CreatedAtUtc = DateTime.UtcNow,
            };
            db.WishlistSources.Add(source);
        }
        else
        {
            source.AutoSync = autoSync;
            source.Name = name;
            source.ImageUrl = imageUrl;
        }

        await db.SaveChangesAsync(ct);
        return source;
    }

    public async Task<WishlistSyncResult> SyncSourceAsync(
        Guid ownerId, WishlistSource source, CancellationToken ct, int? maxPages = null,
        Func<int, CancellationToken, Task>? onBatchPersisted = null)
    {
        var holder = await QuotaHolder.OfAsync(db, ownerId, ct);
        var room = await MemberQuotas.RequestsAsync(db, options.Value, holder, ct);
        var budget = new AddBudget(db, options.Value, holder, room);
        return source.SourceType switch
        {
            WishlistSourceType.DeezerPlaylist => await SyncDeezerSourceAsync(ownerId, source, budget, ct, onBatchPersisted),
            WishlistSourceType.YouTubePlaylist => await SyncYouTubeSourceAsync(ownerId, source, budget, ct, onBatchPersisted),
            WishlistSourceType.SpotifyArchivePlaylist => await SyncSpotifyArchiveSourceAsync(ownerId, source, budget, ct, onBatchPersisted),
            _ => await SyncSpotifySourceAsync(ownerId, source, budget, ct, maxPages, onBatchPersisted),
        };
    }

    /// <summary>
    /// The new items one sync may still add, and how many it had to leave out. Each save of new items
    /// runs inside <see cref="AdmitAsync"/>, which reads the room again and holds it until the save, so
    /// a sync running beside another writer for the same owner never adds past the quota.
    /// </summary>
    private sealed class AddBudget(MusicHoarderDbContext db, MusicEnricherOptions options, QuotaHolder holder, QuotaRoom initialRoom)
    {
        private int _room = initialRoom.Remaining;
        private bool _omissionPersisted;

        public int LeftOut { get; private set; }

        public bool CutShort => LeftOut > 0;

        public int Remaining => _room;

        /// <summary>No room as of the last read, so a track that costs a provider request to describe is left out first.</summary>
        public bool Spent => _room == 0;

        /// <summary>The quota limits the owner, so an admission holds their lock and other writers wait on it.</summary>
        public bool Limited { get; private set; } = initialRoom.Limit is not null;

        public bool NeedsFirstOmissionPersist => CutShort && !_omissionPersisted;

        public void MarkOmissionPersisted() => _omissionPersisted = true;

        public async Task<IDisposable> AdmitAsync(CancellationToken ct)
        {
            var admission = await MemberQuotas.AdmitRequestsAsync(db, options, holder, ct);
            _room = admission.Room.Remaining;
            Limited = admission.Room.Limit is not null;
            return admission;
        }

        /// <summary>Takes a slot for one new item, or counts it as left out when none is left.</summary>
        public bool TryTake()
        {
            if (_room > 0)
            {
                _room--;
                return true;
            }
            LeftOut++;
            return false;
        }

        /// <summary>Returns a slot taken for an item that collided with a concurrent insert (23505).</summary>
        public void Refund() => _room++;

        public void LeaveOut() => LeftOut++;

        /// <summary>Records on the source whether tracks are still left out (<see cref="WishlistSource.CutShortByQuota"/>).</summary>
        public void Record(WishlistSource source, bool readWholeList)
        {
            if (!CutShort && !readWholeList)
                return;
            if ((holder.Exempt || options.MemberMaxOutstandingRequests <= 0) && !source.CutShortByQuota)
                return;

            source.CutShortByQuota = CutShort;
            db.Entry(source).Property(s => s.CutShortByQuota).IsModified = true;
        }

        public async Task PersistFirstOmissionAsync(WishlistSource source, CancellationToken ct)
        {
            if (!NeedsFirstOmissionPersist)
                return;

            Record(source, readWholeList: false);
            await db.SaveChangesAsync(ct);
            _omissionPersisted = true;
        }
    }

    private static readonly ConcurrentDictionary<int, SemaphoreSlim> SourceFinalizeGates = new();

    private static async Task<IDisposable> LockSourceFinalizeAsync(int sourceId, CancellationToken ct)
    {
        var gate = SourceFinalizeGates.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private async Task<WishlistSyncResult> SyncSpotifySourceAsync(
        Guid ownerId, WishlistSource source, AddBudget budget, CancellationToken ct, int? maxPages,
        Func<int, CancellationToken, Task>? onBatchPersisted)
    {
        if (!LibraryOwner.Owns(ownerId))
            return new WishlistSyncResult(source.Id, 0, 0);
        // Dedupe against everything already on the owner's wishlist (any source). The set is also
        // seeded as we insert, so a track that recurs within the same fetch counts as already-present.
        var existingIds = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.SpotifyTrackId != null)
            .Select(w => w.SpotifyTrackId!)
            .ToListAsync(ct);
        var seen = new HashSet<string>(existingIds, StringComparer.Ordinal);

        var added = 0;
        var alreadyPresent = 0;
        var offset = 0;
        var pagesFetched = 0;
        // The remote list in order, for the source's playlist. Only a read that reached the end is
        // recorded: the fast poll's first pages are not the whole playlist.
        var remoteOrder = new List<string>();
        var complete = false;

        // Page through Spotify and persist each page as we go. A large library (thousands of liked
        // songs) is dozens of sequential Spotify calls — far longer than an HTTP request should run,
        // so callers snapshot in the background. Per-page SaveChanges makes items appear progressively
        // and survive a cancellation mid-snapshot instead of rolling the whole batch back.
        while (true)
        {
            var (items, entries, total) = await FetchSpotifyPageAsync(source, offset, ct);
            if (entries == 0)
            {
                complete = true;
                break;
            }

            var now = DateTime.UtcNow;
            var pageAdded = 0;
            using (await budget.AdmitAsync(ct))
            {
                foreach (var track in items)
                {
                    if (string.IsNullOrEmpty(track.SpotifyId)) continue;
                    remoteOrder.Add(track.SpotifyId);
                    if (!seen.Add(track.SpotifyId))
                    {
                        alreadyPresent++;
                        continue;
                    }
                    if (!budget.TryTake()) continue;

                    db.WishlistItems.Add(new WishlistItem
                    {
                        OwnerUserId = ownerId,
                        WishlistSourceId = source.Id,
                        SpotifyTrackId = track.SpotifyId,
                        Title = track.Title,
                        Artist = track.Artist,
                        Album = track.Album,
                        Isrc = track.Isrc,
                        DurationMs = track.DurationMs,
                        AlbumArt = track.AlbumArt,
                        SpotifyAddedAtUtc = track.AddedAt == default ? null : track.AddedAt,
                        Status = WishlistItemStatus.Pending,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now,
                    });
                    added++;
                    pageAdded++;
                }

                await db.SaveChangesAsync(ct);
            }

            if (pageAdded > 0 && onBatchPersisted is not null)
                await onBatchPersisted(pageAdded, ct);

            offset += entries;
            if (offset >= total)
            {
                complete = true;
                break;
            }

            // Fast poll: stop after the bounded number of newest-first pages. The next full sweep
            // (no cap) reconciles anything older this shallow window didn't reach.
            if (maxPages is { } cap && ++pagesFetched >= cap) break;
        }

        if (complete)
        {
            var itemIdBySpotifyId = await db.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.OwnerUserId == ownerId && w.SpotifyTrackId != null && remoteOrder.Contains(w.SpotifyTrackId))
                .Select(w => new { w.Id, w.SpotifyTrackId })
                .ToDictionaryAsync(w => w.SpotifyTrackId!, w => w.Id, StringComparer.Ordinal, ct);
            await RecordSourceTracksAsync(source, OrderedItemIds(remoteOrder, itemIdBySpotifyId), ct);

            // Spotify redraws a playlist's mosaic cover under a new URL when its tracks change, so the
            // one stored when the source was added goes stale. The tracks are saved by now, so a failed
            // lookup keeps the stored cover rather than failing the sync.
            if (source.SourceType == WishlistSourceType.Playlist && !string.IsNullOrWhiteSpace(source.SpotifyPlaylistId))
            {
                try
                {
                    var lookup = await spotifyApi.GetPlaylistAsync(source.SpotifyPlaylistId, ct);
                    if (lookup is { Found: true, Playlist: { } described })
                        Describe(source, described.Name, described.ImageUrl);
                }
                catch (HttpRequestException ex)
                {
                    logger.LogWarning(ex, "Wishlist source {SourceId}: could not refresh the playlist's name and cover", source.Id);
                }
            }
        }

        budget.Record(source, complete);
        source.LastSyncedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (added > 0)
            logger.LogInformation("Wishlist source {SourceId} ({Name}): added {Added} new items", source.Id, LogSanitizer.ForLog(source.Name), added);

        return new WishlistSyncResult(source.Id, added, alreadyPresent, budget.LeftOut);
    }

    /// <summary>
    /// Appends an archived Spotify playlist's new tracks. The archive is a daily snapshot read without
    /// a Spotify account, and its tracklist is always complete, so a source is recorded in full and
    /// skipped while the snapshot id has not moved. When the archive cannot answer nothing changes.
    /// </summary>
    private async Task<WishlistSyncResult> SyncSpotifyArchiveSourceAsync(
        Guid ownerId, WishlistSource source, AddBudget budget, CancellationToken ct,
        Func<int, CancellationToken, Task>? onBatchPersisted)
    {
        if (string.IsNullOrWhiteSpace(source.SpotifyPlaylistId))
            return new WishlistSyncResult(source.Id, 0, 0);

        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationDiscoverArchive, ct))
        {
            logger.LogDebug("Skipping archived Spotify playlist sync for source {SourceId}: archive provider disabled", source.Id);
            return new WishlistSyncResult(source.Id, 0, 0);
        }

        var archived = await spotifyArchive.GetTracksAsync(source.SpotifyPlaylistId, ct);
        if (archived is null)
        {
            logger.LogWarning("Wishlist source {SourceId}: the Spotify playlist archive has no tracklist for it; left unchanged", source.Id);
            return new WishlistSyncResult(source.Id, 0, 0);
        }

        var snapshotId = archived.Playlist.SnapshotId;
        if (source.TracksRecordedAtUtc is not null
            && !source.CutShortByQuota
            && !string.IsNullOrEmpty(snapshotId)
            && string.Equals(snapshotId, source.RemoteChecksum, StringComparison.Ordinal))
        {
            source.LastSyncedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return new WishlistSyncResult(source.Id, 0, 0);
        }

        var added = 0;
        var alreadyPresent = 0;
        var now = DateTime.UtcNow;
        var remoteOrder = new List<string>(archived.Tracks.Count);
        using (await budget.AdmitAsync(ct))
        {
            // Read under the admission, so a track another of the owner's requests saved meanwhile is present.
            var existingIds = await db.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.OwnerUserId == ownerId && w.SpotifyTrackId != null)
                .Select(w => w.SpotifyTrackId!)
                .ToListAsync(ct);
            var seen = new HashSet<string>(existingIds, StringComparer.Ordinal);
            foreach (var track in archived.Tracks)
            {
                remoteOrder.Add(track.SpotifyTrackId);
                if (!seen.Add(track.SpotifyTrackId))
                {
                    alreadyPresent++;
                    continue;
                }
                if (!budget.TryTake()) continue;

                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = ownerId,
                    WishlistSourceId = source.Id,
                    SpotifyTrackId = track.SpotifyTrackId,
                    Title = track.Title,
                    Artist = ArchiveFormat.ArtistCredit(track.Artists),
                    Album = track.Album,
                    DurationMs = track.DurationMs,
                    SpotifyAddedAtUtc = track.AddedAtUtc,
                    Status = WishlistItemStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                });
                added++;
            }
            budget.Record(source, readWholeList: false);
            await db.SaveChangesAsync(ct);
        }

        if (added > 0 && onBatchPersisted is not null)
            await onBatchPersisted(added, ct);

        using (await LockSourceFinalizeAsync(source.Id, ct))
        {
            var itemIdBySpotifyId = await db.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.OwnerUserId == ownerId && w.SpotifyTrackId != null && remoteOrder.Contains(w.SpotifyTrackId))
                .Select(w => new { w.Id, w.SpotifyTrackId })
                .ToDictionaryAsync(w => w.SpotifyTrackId!, w => w.Id, StringComparer.Ordinal, ct);
            await RecordSourceTracksAsync(source, OrderedItemIds(remoteOrder, itemIdBySpotifyId), ct);

            // A sync the quota cut short leaves no snapshot id to skip on, as a Deezer one leaves no checksum.
            // Force IsModified when clearing to null so a concurrent complete sync's checksum cannot survive.
            source.RemoteChecksum = budget.CutShort ? null : snapshotId;
            if (budget.CutShort)
                db.Entry(source).Property(s => s.RemoteChecksum).IsModified = true;
            budget.Record(source, readWholeList: true);
            source.LastSyncedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (added > 0)
            logger.LogInformation("Wishlist source {SourceId} ({Name}): added {Added} new archived Spotify items", source.Id, LogSanitizer.ForLog(source.Name), added);

        return new WishlistSyncResult(source.Id, added, alreadyPresent, budget.LeftOut);
    }

    private sealed record DeezerChunkEntry(DeezerPlaylistTrack Track, int OrderSlot);

    private sealed record HydratedDeezerTrack(DeezerPlaylistTrack Track, int OrderSlot, string? Isrc, string? SpotifyId);

    private async Task<WishlistSyncResult> SyncDeezerSourceAsync(
        Guid ownerId, WishlistSource source, AddBudget budget, CancellationToken ct,
        Func<int, CancellationToken, Task>? onBatchPersisted)
    {
        if (string.IsNullOrWhiteSpace(source.DeezerPlaylistId))
            return new WishlistSyncResult(source.Id, 0, 0);

        var playlist = await deezer.GetPlaylistAsync(source.DeezerPlaylistId, ct);
        if (playlist is not null)
            Describe(source, playlist.Title, playlist.CoverUrl);

        // Skip-if-unchanged: Deezer's tracklist checksum is stable while the playlist's tracks are, so a
        // matching stored checksum means there's nothing new to page — unless the tracklist was never
        // recorded for the source's playlist, which needs one complete read.
        if (playlist is not null
            && source.TracksRecordedAtUtc is not null
            && !source.CutShortByQuota
            && !string.IsNullOrEmpty(playlist.Checksum)
            && string.Equals(playlist.Checksum, source.RemoteChecksum, StringComparison.Ordinal))
        {
            source.LastSyncedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return new WishlistSyncResult(source.Id, 0, 0);
        }

        // Dedupe against the owner's existing wishlist by both provider keys: a track already present via
        // Deezer OR via a resolved Spotify id must not be re-added.
        var existing = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId)
            .Select(w => new { w.SpotifyTrackId, w.DeezerTrackId })
            .ToListAsync(ct);
        var seenDeezer = new HashSet<string>(
            existing.Where(e => e.DeezerTrackId != null).Select(e => e.DeezerTrackId!), StringComparer.Ordinal);
        var seenSpotify = new HashSet<string>(
            existing.Where(e => e.SpotifyTrackId != null).Select(e => e.SpotifyTrackId!), StringComparer.Ordinal);

        var tracksResult = await deezer.GetPlaylistTracksAsync(source.DeezerPlaylistId, ct: ct);
        var tracks = tracksResult.Tracks;

        var added = 0;
        var alreadyPresent = 0;
        // Each remote track's key, in original playlist order: its Deezer id, plus the Spotify id when
        // that is what an existing item was deduplicated on. Indexed by track position so chunked parallel
        // hydration preserves exact remote ordering.
        var remoteOrderSlots = new (string DeezerId, string? SpotifyId)?[tracks.Count];
        HashSet<string>? recordedThroughSpotify = null;
        ISpotifyIsrcSession? isrcSession = null;

        var index = 0;
        while (index < tracks.Count)
        {
            ct.ThrowIfCancellationRequested();

            // Collect one chunk of unseen tracks, capped to remaining quota when limited and no
            // recorded Spotify-linked tracks still need lookup to stay linked on the playlist.
            var chunkLimit = budget.Limited
                && (recordedThroughSpotify is null || recordedThroughSpotify.Count == 0)
                && budget.Remaining > 0
                ? Math.Min(DeezerChunkSize, budget.Remaining)
                : DeezerChunkSize;
            var chunk = new List<DeezerChunkEntry>(chunkLimit);

            while (index < tracks.Count && chunk.Count < chunkLimit)
            {
                ct.ThrowIfCancellationRequested();
                var trackIndex = index++;
                var track = tracks[trackIndex];
                if (string.IsNullOrEmpty(track.Id)) continue;

                if (!seenDeezer.Add(track.Id))
                {
                    remoteOrderSlots[trackIndex] = (track.Id, null);
                    alreadyPresent++;
                    continue;
                }

                // Left out before the lookups below, which cost two provider calls a track, unless the
                // playlist's recorded tracks hold one only a lookup finds: linking it adds no request.
                if (budget.Spent)
                {
                    recordedThroughSpotify ??= await RecordedThroughSpotifyAsync(source, tracks, ct);
                    if (recordedThroughSpotify.Count == 0)
                    {
                        budget.LeaveOut();
                        await budget.PersistFirstOmissionAsync(source, ct);
                        continue;
                    }
                }

                chunk.Add(new DeezerChunkEntry(track, trackIndex));
            }

            if (chunk.Count == 0)
                continue;

            // Resolve Spotify app credentials once per sync rather than per track.
            isrcSession ??= await isrcResolver.CreateSessionAsync(ct);

            // Hydrate each chunk's tracks concurrently with bounded parallelism (no DbContext usage).
            var hydrated = new HydratedDeezerTrack[chunk.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, chunk.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = DeezerMaxConcurrency,
                    CancellationToken = ct,
                },
                async (slot, itemCt) =>
                {
                    var entry = chunk[slot];
                    var detail = await deezer.LookupByIdAsync(entry.Track.Id, itemCt);
                    var isrc = detail?.Isrc;
                    var spotifyId = await isrcSession.ResolveTrackIdByIsrcAsync(isrc, itemCt);
                    hydrated[slot] = new HydratedDeezerTrack(entry.Track, entry.OrderSlot, isrc, spotifyId);
                });

            // Reassemble in original playlist order and dedupe resolved Spotify ids against seenSpotify.
            var candidates = new List<HydratedDeezerTrack>(hydrated.Length);
            foreach (var h in hydrated)
            {
                remoteOrderSlots[h.OrderSlot] = (h.Track.Id, h.SpotifyId);
                if (h.SpotifyId is not null && !seenSpotify.Add(h.SpotifyId))
                {
                    recordedThroughSpotify?.Remove(h.SpotifyId);
                    alreadyPresent++;
                    continue;
                }
                candidates.Add(h);
            }

            if (candidates.Count == 0)
                continue;

            var chunkAdded = 0;
            using (await budget.AdmitAsync(ct))
            {
                HashSet<string>? existingDeezerInDb = null;
                HashSet<string>? existingSpotifyInDb = null;
                if (budget.Limited)
                {
                    var candidateDeezerIds = candidates.Select(c => c.Track.Id).ToList();
                    var candidateSpotifyIds = candidates
                        .Where(c => c.SpotifyId is not null)
                        .Select(c => c.SpotifyId!)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    var existingInDb = await db.WishlistItems
                        .IgnoreQueryFilters()
                        .Where(w => w.OwnerUserId == ownerId
                            && ((w.DeezerTrackId != null && candidateDeezerIds.Contains(w.DeezerTrackId))
                                || (w.SpotifyTrackId != null && candidateSpotifyIds.Contains(w.SpotifyTrackId))))
                        .Select(w => new { w.DeezerTrackId, w.SpotifyTrackId })
                        .ToListAsync(ct);
                    existingDeezerInDb = existingInDb
                        .Where(e => e.DeezerTrackId is not null)
                        .Select(e => e.DeezerTrackId!)
                        .ToHashSet(StringComparer.Ordinal);
                    existingSpotifyInDb = existingInDb
                        .Where(e => e.SpotifyTrackId is not null)
                        .Select(e => e.SpotifyTrackId!)
                        .ToHashSet(StringComparer.Ordinal);
                }

                var now = DateTime.UtcNow;
                var batch = new List<WishlistItem>(candidates.Count);
                foreach (var c in candidates)
                {
                    if ((existingDeezerInDb is not null && existingDeezerInDb.Contains(c.Track.Id))
                        || (c.SpotifyId is not null && existingSpotifyInDb is not null && existingSpotifyInDb.Contains(c.SpotifyId)))
                    {
                        // Another of the owner's requests saved it since the dedupe set was read.
                        alreadyPresent++;
                        continue;
                    }
                    if (!budget.TryTake())
                        continue;

                    var item = new WishlistItem
                    {
                        OwnerUserId = ownerId,
                        WishlistSourceId = source.Id,
                        SpotifyTrackId = c.SpotifyId,
                        DeezerTrackId = c.Track.Id,
                        Title = c.Track.Title,
                        Artist = c.Track.Artist,
                        Album = c.Track.Album,
                        Isrc = c.Isrc,
                        DurationMs = c.Track.DurationMs,
                        AlbumArt = c.Track.CoverUrl,
                        SpotifyAddedAtUtc = null,
                        Status = WishlistItemStatus.Pending,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now,
                    };
                    batch.Add(item);
                    db.WishlistItems.Add(item);
                }

                var (saved, collided) = await SaveChunkWithUniqueFallbackAsync(
                    source,
                    batch,
                    budget,
                    item => $"Deezer track {item.DeezerTrackId}",
                    ct);
                chunkAdded = saved;
                added += saved;
                alreadyPresent += collided;
            }

            if (chunkAdded > 0 && onBatchPersisted is not null)
                await onBatchPersisted(chunkAdded, ct);
        }

        var remoteOrder = new List<(string DeezerId, string? SpotifyId)>(tracks.Count);
        foreach (var slot in remoteOrderSlots)
        {
            if (slot is { } entry)
                remoteOrder.Add(entry);
        }

        // Only advance the skip-if-unchanged checksum when the whole tracklist was fetched and added. A
        // mid-run page failure leaves the inserted items persisted but the checksum unset, so the next
        // sync retries the missing tail instead of the checksum-skip permanently hiding it. A quota that
        // ran out clears it (marked modified even if originally null so an overlapping complete sync's
        // checksum cannot survive behind CutShortByQuota).
        using (await LockSourceFinalizeAsync(source.Id, ct))
        {
            if (budget.CutShort)
            {
                source.RemoteChecksum = null;
                db.Entry(source).Property(s => s.RemoteChecksum).IsModified = true;
            }
            else if (tracksResult.IsComplete)
            {
                source.RemoteChecksum = playlist?.Checksum;
            }
            if (tracksResult.IsComplete)
                await RecordDeezerSourceTracksAsync(ownerId, source, remoteOrder, ct);
            budget.Record(source, tracksResult.IsComplete);
            source.LastSyncedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (added > 0)
            logger.LogInformation("Wishlist source {SourceId} ({Name}): added {Added} new Deezer items", source.Id, LogSanitizer.ForLog(source.Name), added);

        return new WishlistSyncResult(source.Id, added, alreadyPresent, budget.LeftOut);
    }

    private sealed record ProbedYouTubeVideo(YouTubePlaylistEntry Entry, string WatchUrl, YouTubeVideoIdentity Video);

    /// <summary>
    /// Appends the playlist's new videos. Each item downloads that exact video — its audio, and for
    /// the library owner the clip itself as the song's music video, whatever the server's
    /// music-video default: the video is why it is on the list. The flat listing carries no channel,
    /// so each new video is probed once for its artist (and, for YouTube Music uploads, its album);
    /// only new videos cost a request.
    /// </summary>
    private async Task<WishlistSyncResult> SyncYouTubeSourceAsync(
        Guid ownerId, WishlistSource source, AddBudget budget, CancellationToken ct,
        Func<int, CancellationToken, Task>? onBatchPersisted)
    {
        if (string.IsNullOrWhiteSpace(source.YouTubePlaylistId))
            return new WishlistSyncResult(source.Id, 0, 0);
        if (!LibraryOwner.Owns(ownerId) && !MemberRequests.MayReadYouTubeList(source.YouTubePlaylistId))
            throw new InvalidOperationException("That YouTube list is tied to an account and is not read for this library.");

        var outcome = await youTubePlaylists.ReadAsync(source.YouTubePlaylistId, maxEntries: null, ownerId, ct);
        if (!outcome.Ok)
            throw new InvalidOperationException(
                $"Could not read the YouTube playlist: {outcome.Hint ?? outcome.Detail ?? "no detail from yt-dlp"}");
        var playlist = outcome.Playlist!;

        // Dedupe by video against every row of the owner's wishlist, from any source. A video pasted by
        // hand before YouTubeVideoId existed carries its id only inside its SourceUrl.
        var existing = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && (w.YouTubeVideoId != null || w.SourceUrl != null))
            .Select(w => new { w.YouTubeVideoId, w.SourceUrl })
            .ToListAsync(ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in existing)
        {
            if (row.YouTubeVideoId is { } videoId)
                seen.Add(videoId);
            else if (ImportUrlParser.TryParse(row.SourceUrl, out var kind, out var parsedId) && kind == ImportUrlKind.YouTube)
                seen.Add(parsedId);
        }

        var entries = playlist.Entries;
        var added = 0;
        var alreadyPresent = 0;
        var index = 0;

        while (index < entries.Count)
        {
            ct.ThrowIfCancellationRequested();

            var chunkLimit = budget.Limited && budget.Remaining > 0
                ? Math.Min(YouTubeChunkSize, budget.Remaining)
                : YouTubeChunkSize;
            var chunk = new List<YouTubePlaylistEntry>(chunkLimit);

            while (index < entries.Count && chunk.Count < chunkLimit)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries[index++];
                if (!seen.Add(entry.VideoId))
                {
                    alreadyPresent++;
                    continue;
                }

                // Left out before the re-check and the probe below, which is a YouTube request.
                if (budget.Spent)
                {
                    budget.LeaveOut();
                    await budget.PersistFirstOmissionAsync(source, ct);
                    continue;
                }

                chunk.Add(entry);
            }

            if (chunk.Count == 0)
                continue;

            // Batched pre-probe re-check: a first snapshot is slow, and the periodic sweep can reach the
            // same playlist while it runs. Skip anything another run stored since `seen` was read so we
            // don't spend yt-dlp probes on it.
            var chunkVideoIds = chunk.Select(e => e.VideoId).ToList();
            var existingPreProbe = await db.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.OwnerUserId == ownerId && w.YouTubeVideoId != null && chunkVideoIds.Contains(w.YouTubeVideoId))
                .Select(w => w.YouTubeVideoId!)
                .ToListAsync(ct);
            var existingPreProbeSet = existingPreProbe.ToHashSet(StringComparer.Ordinal);

            var toProbe = new List<YouTubePlaylistEntry>(chunk.Count);
            foreach (var entry in chunk)
            {
                if (existingPreProbeSet.Contains(entry.VideoId))
                {
                    alreadyPresent++;
                    continue;
                }
                toProbe.Add(entry);
            }

            if (toProbe.Count == 0)
                continue;

            // Probe this chunk's videos concurrently with bounded parallelism (no DbContext usage).
            var probed = new ProbedYouTubeVideo[toProbe.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, toProbe.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = YouTubeMaxConcurrency,
                    CancellationToken = ct,
                },
                async (slot, itemCt) =>
                {
                    var entry = toProbe[slot];
                    var watchUrl = ImportUrlParser.YouTubeWatchUrl(entry.VideoId);
                    var video = await DescribeVideoAsync(entry, watchUrl, ownerId, itemCt);
                    probed[slot] = new ProbedYouTubeVideo(entry, watchUrl, video);
                });

            var chunkAdded = 0;
            using (await budget.AdmitAsync(ct))
            {
                HashSet<string>? existingInDbSet = null;
                if (budget.Limited)
                {
                    var probedVideoIds = probed.Select(p => p.Entry.VideoId).ToList();
                    var existingInDb = await db.WishlistItems
                        .IgnoreQueryFilters()
                        .Where(w => w.OwnerUserId == ownerId && w.YouTubeVideoId != null && probedVideoIds.Contains(w.YouTubeVideoId))
                        .Select(w => w.YouTubeVideoId!)
                        .ToListAsync(ct);
                    existingInDbSet = existingInDb.ToHashSet(StringComparer.Ordinal);
                }

                var now = DateTime.UtcNow;
                var batch = new List<WishlistItem>(probed.Length);
                foreach (var p in probed)
                {
                    if (existingInDbSet is not null && existingInDbSet.Contains(p.Entry.VideoId))
                    {
                        // Another of the owner's requests saved it while this video was being probed.
                        alreadyPresent++;
                        continue;
                    }
                    if (!budget.TryTake())
                        continue;

                    var item = new WishlistItem
                    {
                        OwnerUserId = ownerId,
                        WishlistSourceId = source.Id,
                        YouTubeVideoId = p.Entry.VideoId,
                        SourceUrl = p.WatchUrl,
                        Title = p.Video.Title,
                        Artist = p.Video.Artist,
                        Album = p.Video.Album,
                        DurationMs = p.Video.DurationMs,
                        AlbumArt = p.Video.CoverUrl,
                        // Music videos are the library owner's alone (the processor fetches none for anyone else).
                        DownloadMusicVideo = LibraryOwner.Owns(ownerId),
                        // No save date: YouTube's flat listing does not say when a video was added, and this
                        // column is read as "when you saved it on Spotify".
                        SpotifyAddedAtUtc = null,
                        Status = WishlistItemStatus.Pending,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now,
                    };
                    batch.Add(item);
                    db.WishlistItems.Add(item);
                }

                var (saved, collided) = await SaveChunkWithUniqueFallbackAsync(
                    source,
                    batch,
                    budget,
                    item => $"YouTube video {item.YouTubeVideoId}",
                    ct);
                chunkAdded = saved;
                added += saved;
                alreadyPresent += collided;
            }

            if (chunkAdded > 0 && onBatchPersisted is not null)
                await onBatchPersisted(chunkAdded, ct);
        }

        using (await LockSourceFinalizeAsync(source.Id, ct))
        {
            await RecordYouTubeSourceTracksAsync(ownerId, source, playlist.Entries.Select(e => e.VideoId).ToList(), ct);

            // A source created while YouTube could not be read, and named after its id, catches up here.
            Describe(source, playlist.Title, playlist.ThumbnailUrl);
            budget.Record(source, readWholeList: true);
            source.LastSyncedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (added > 0)
            logger.LogInformation("Wishlist source {SourceId} ({Name}): added {Added} new YouTube videos", source.Id, LogSanitizer.ForLog(source.Name), added);

        return new WishlistSyncResult(source.Id, added, alreadyPresent, budget.LeftOut);
    }

    /// <summary>
    /// Persists a chunk of new wishlist items in one <see cref="DbContext.SaveChangesAsync"/> call.
    /// On a PostgreSQL unique violation (23505), detaches the batch and falls back to per-item saves
    /// within the same admission so concurrent inserts skip only the colliding row and refund its slot.
    /// </summary>
    private async Task<(int Saved, int Collided)> SaveChunkWithUniqueFallbackAsync(
        WishlistSource source,
        List<WishlistItem> batch,
        AddBudget budget,
        Func<WishlistItem, string> describeItem,
        CancellationToken ct)
    {
        var needsOmissionPersist = budget.NeedsFirstOmissionPersist;
        if (needsOmissionPersist)
            budget.Record(source, readWholeList: false);

        if (batch.Count == 0)
        {
            if (needsOmissionPersist)
            {
                await db.SaveChangesAsync(ct);
                budget.MarkOmissionPersisted();
            }
            return (0, 0);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            if (needsOmissionPersist)
                budget.MarkOmissionPersisted();
            return (batch.Count, 0);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            foreach (var item in batch)
                db.Entry(item).State = EntityState.Detached;

            var saved = 0;
            var collided = 0;
            foreach (var item in batch)
            {
                item.Id = 0;
                db.WishlistItems.Add(item);
                try
                {
                    await db.SaveChangesAsync(ct);
                    saved++;
                    if (needsOmissionPersist)
                    {
                        budget.MarkOmissionPersisted();
                        needsOmissionPersist = false;
                    }
                }
                catch (DbUpdateException itemEx) when (IsUniqueViolation(itemEx))
                {
                    db.Entry(item).State = EntityState.Detached;
                    budget.Refund();
                    collided++;
                    logger.LogInformation("{Item} was already on the wishlist; skipped", describeItem(item));
                }
            }

            if (needsOmissionPersist)
            {
                await db.SaveChangesAsync(ct);
                budget.MarkOmissionPersisted();
            }

            return (saved, collided);
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };

    /// <summary>
    /// The Spotify ids of the source's recorded tracks that no Deezer id in <paramref name="tracks"/>
    /// names: items linked to the playlist through a Spotify id, which only a lookup finds again.
    /// </summary>
    private async Task<HashSet<string>> RecordedThroughSpotifyAsync(
        WishlistSource source, IReadOnlyList<DeezerPlaylistTrack> tracks, CancellationToken ct)
    {
        var read = tracks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var recorded = await db.WishlistSourceTracks
            .IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id && t.WishlistItem.SpotifyTrackId != null)
            .Select(t => new { t.WishlistItem.SpotifyTrackId, t.WishlistItem.DeezerTrackId })
            .ToListAsync(ct);
        return recorded
            .Where(r => r.DeezerTrackId is null || !read.Contains(r.DeezerTrackId))
            .Select(r => r.SpotifyTrackId!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private async Task RecordDeezerSourceTracksAsync(
        Guid ownerId, WishlistSource source, IReadOnlyList<(string DeezerId, string? SpotifyId)> remoteOrder, CancellationToken ct)
    {
        var deezerIds = remoteOrder.Select(t => t.DeezerId).Distinct().ToList();
        var spotifyIds = remoteOrder.Where(t => t.SpotifyId != null).Select(t => t.SpotifyId!).Distinct().ToList();
        var items = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId
                && ((w.DeezerTrackId != null && deezerIds.Contains(w.DeezerTrackId))
                    || (w.SpotifyTrackId != null && spotifyIds.Contains(w.SpotifyTrackId))))
            .Select(w => new { w.Id, w.DeezerTrackId, w.SpotifyTrackId })
            .ToListAsync(ct);
        var byDeezer = items.Where(i => i.DeezerTrackId != null)
            .GroupBy(i => i.DeezerTrackId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(i => i.Id), StringComparer.Ordinal);
        var bySpotify = items.Where(i => i.SpotifyTrackId != null)
            .GroupBy(i => i.SpotifyTrackId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(i => i.Id), StringComparer.Ordinal);

        var ordered = new List<int>(remoteOrder.Count);
        foreach (var (deezerId, spotifyId) in remoteOrder)
        {
            if (byDeezer.TryGetValue(deezerId, out var id)
                || (spotifyId is not null && bySpotify.TryGetValue(spotifyId, out id)))
                ordered.Add(id);
        }
        await RecordSourceTracksAsync(source, ordered, ct);
    }

    private async Task RecordYouTubeSourceTracksAsync(
        Guid ownerId, WishlistSource source, IReadOnlyList<string> videoIds, CancellationToken ct)
    {
        var itemIdByVideo = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.YouTubeVideoId != null && videoIds.Contains(w.YouTubeVideoId))
            .Select(w => new { w.Id, w.YouTubeVideoId })
            .ToDictionaryAsync(w => w.YouTubeVideoId!, w => w.Id, StringComparer.Ordinal, ct);

        // A video pasted by hand before YouTubeVideoId existed carries its id only inside its SourceUrl.
        if (videoIds.Any(v => !itemIdByVideo.ContainsKey(v)))
        {
            var legacy = await db.WishlistItems
                .IgnoreQueryFilters()
                .Where(w => w.OwnerUserId == ownerId && w.YouTubeVideoId == null && w.SourceUrl != null)
                .Select(w => new { w.Id, w.SourceUrl })
                .ToListAsync(ct);
            foreach (var row in legacy)
            {
                if (ImportUrlParser.TryParse(row.SourceUrl, out var kind, out var videoId)
                    && kind == ImportUrlKind.YouTube)
                    itemIdByVideo.TryAdd(videoId, row.Id);
            }
        }

        await RecordSourceTracksAsync(source, OrderedItemIds(videoIds, itemIdByVideo), ct);
    }

    private static List<int> OrderedItemIds(IReadOnlyList<string> remoteOrder, IReadOnlyDictionary<string, int> itemIdByKey)
    {
        var ordered = new List<int>(remoteOrder.Count);
        foreach (var key in remoteOrder)
        {
            if (itemIdByKey.TryGetValue(key, out var id))
                ordered.Add(id);
        }
        return ordered;
    }

    /// <summary>
    /// Records the remote list's tracks, in order, as the source's <see cref="WishlistSourceTrack"/>
    /// rows (a track listed twice keeps its first place). Rows are reused by position, so an unchanged
    /// list writes nothing and a track appended at the end is one insert.
    /// </summary>
    private async Task RecordSourceTracksAsync(WishlistSource source, IReadOnlyList<int> itemIds, CancellationToken ct)
    {
        var ordered = itemIds.Distinct().ToList();
        var rows = await db.WishlistSourceTracks
            .IgnoreQueryFilters()
            .Where(t => t.WishlistSourceId == source.Id)
            .OrderBy(t => t.Position)
            .ToListAsync(ct);

        for (var i = 0; i < ordered.Count; i++)
        {
            if (i < rows.Count)
            {
                rows[i].Position = i;
                rows[i].WishlistItemId = ordered[i];
            }
            else
            {
                db.WishlistSourceTracks.Add(new WishlistSourceTrack
                {
                    WishlistSourceId = source.Id,
                    Position = i,
                    WishlistItemId = ordered[i],
                });
            }
        }
        if (rows.Count > ordered.Count)
            db.WishlistSourceTracks.RemoveRange(rows.Skip(ordered.Count));

        source.TracksRecordedAtUtc ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private sealed record YouTubeVideoIdentity(string Title, string Artist, string? Album, int DurationMs, string? CoverUrl);

    /// <summary>
    /// What a new playlist video is, for the wishlist row and the tags the downloader stamps. The probe
    /// reads the video's own page (YouTube Music's artist/track fields, else the channel); when it fails
    /// the video title alone is split as "Artist - Title". Upload noise such as "(Official Music Video)"
    /// is stripped from the title either way: no one edits these rows before they download, and that
    /// noise in TITLE is what sends a downloaded track to review instead of a match.
    /// </summary>
    private async Task<YouTubeVideoIdentity> DescribeVideoAsync(
        YouTubePlaylistEntry entry, string watchUrl, Guid ownerId, CancellationToken ct)
    {
        var probe = await youTubeVideos.ProbeAsync(watchUrl, ownerId, ct);
        if (probe.Result is { } r)
            return new YouTubeVideoIdentity(
                CleanTitle(r.Title), r.Artist, r.Album,
                r.DurationMs > 0 ? r.DurationMs : entry.DurationMs,
                r.ThumbnailUrl ?? ImportUrlParser.YouTubeThumbnailUrl(entry.VideoId));

        var (artist, title) = YouTubeMetadataResolver.Derive(entry.Title, track: null, artist: null, uploader: null);
        return new YouTubeVideoIdentity(
            CleanTitle(title), artist, Album: null, entry.DurationMs, ImportUrlParser.YouTubeThumbnailUrl(entry.VideoId));
    }

    private static string CleanTitle(string title)
    {
        var cleaned = MusicVideoCandidateRanker.StripNoiseSegments(title);
        return cleaned.Length > 0 ? cleaned : title.Trim();
    }

    /// <summary>
    /// Takes the name and cover a sync just read, so a rename or a new cover on the remote playlist
    /// reaches its playlist here. A cover the remote did not give keeps the stored one.
    /// </summary>
    private static void Describe(WishlistSource source, string? name, string? imageUrl)
    {
        if (!string.IsNullOrWhiteSpace(name))
            source.Name = name;
        source.ImageUrl = imageUrl ?? source.ImageUrl;
    }


    private async Task<(IReadOnlyList<SpotifyTrackItem> Items, int Entries, int Total)> FetchSpotifyPageAsync(
        WishlistSource source, int offset, CancellationToken ct)
    {
        if (source.SourceType == WishlistSourceType.LikedSongs)
        {
            var page = await spotifyApi.GetLikedSongsAsync(offset, Page, ct);
            return (page.Items, page.Entries, page.Total);
        }

        if (!string.IsNullOrWhiteSpace(source.SpotifyPlaylistId))
        {
            var page = await spotifyApi.GetPlaylistTracksAsync(source.SpotifyPlaylistId, offset, Page, ct);
            return (page.Items, page.Entries, page.Total);
        }

        return (Array.Empty<SpotifyTrackItem>(), 0, 0);
    }

    private async Task<(string Name, string? ImageUrl)> ResolveSourceMetadataAsync(
        Guid ownerId, WishlistSourceType type, string? playlistId, CancellationToken ct)
    {
        if (type == WishlistSourceType.LikedSongs)
            return ("Liked Songs", null);

        if (type == WishlistSourceType.YouTubePlaylist)
        {
            // First page only: the name, cover and count, not every video.
            var outcome = string.IsNullOrWhiteSpace(playlistId)
                ? null
                : await youTubePlaylists.ReadAsync(playlistId, maxEntries: 1, ownerId, ct);
            return outcome?.Playlist is { } youTube
                ? (youTube.Title, youTube.ThumbnailUrl)
                : (playlistId ?? "Playlist", null);
        }

        if (type == WishlistSourceType.SpotifyArchivePlaylist)
        {
            var archived = await spotifyArchive.FindAsync(playlistId ?? "", ct);
            return archived is null
                ? (playlistId ?? "Playlist", null)
                : (archived.Name, await spotifyArchive.GetCoverUrlAsync(archived.Id, ct));
        }

        if (type == WishlistSourceType.DeezerPlaylist)
        {
            var deezerPlaylist = string.IsNullOrWhiteSpace(playlistId)
                ? null
                : await deezer.GetPlaylistAsync(playlistId, ct);
            return deezerPlaylist is null
                ? (playlistId ?? "Playlist", null)
                : (deezerPlaylist.Title, deezerPlaylist.CoverUrl);
        }

        // Spotify playlist: prefer the friendly name + cover from the user's own playlist list, then fall
        // back to a direct playlist fetch (editorial/shared playlists aren't in /me/playlists), then the id.
        var playlists = await spotifyApi.GetPlaylistsAsync(ct);
        var match = playlists.Items.FirstOrDefault(p => p.SpotifyId == playlistId);
        if (match is not null)
            return (match.Name, match.ImageUrl);

        if (!string.IsNullOrWhiteSpace(playlistId))
        {
            var lookup = await spotifyApi.GetPlaylistAsync(playlistId, ct);
            if (lookup.Found && lookup.Playlist is not null)
                return (lookup.Playlist.Name, lookup.Playlist.ImageUrl);
        }

        return (playlistId ?? "Playlist", null);
    }
}
