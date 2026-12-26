using MusicHoarder.Api.Enrichment;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment.AlbumTracklist;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Artists;

/// <summary>What queueing one release did.</summary>
/// <param name="Queued">New wishlist items created.</param>
/// <param name="Requeued">Failed items of this release put back in the queue (explicit requests only).</param>
/// <param name="AlreadyOwned">Tracks the owner already has.</param>
/// <param name="AlreadyQueued">Tracks already on the wishlist, from this release or another.</param>
/// <param name="Capped">Tracks left out because the request's track budget or the owner's request quota ran out.</param>
/// <param name="HitRequestQuota">The owner's request quota left something out: it has no room left.</param>
/// <param name="Error">Set when nothing could be read for the release.</param>
public sealed record ReleaseQueueResult(
    string? Title,
    int? CanonicalAlbumId,
    int Queued,
    int Requeued,
    int AlreadyOwned,
    int AlreadyQueued,
    int Capped,
    bool HitRequestQuota = false,
    string? Error = null)
{
    public static ReleaseQueueResult Failed(string error) => new(null, null, 0, 0, 0, 0, 0, Error: error);
}

/// <summary>One release requested in a batch acquisition.</summary>
public sealed record ReleaseQueueRequest(
    string? Key,
    IReadOnlyList<string> EditionIds,
    ArtistReleaseKinds Kind);

/// <summary>Per-release outcome paired with the caller's release key.</summary>
public sealed record BatchReleaseQueueItem(
    string? Key,
    ReleaseQueueResult Result);

/// <summary>Outcome of a windowed batch acquisition.</summary>
public sealed record ReleaseBatchQueueResult(
    IReadOnlyList<BatchReleaseQueueItem> Results,
    int SkippedReleases);

/// <summary>
/// Queues one catalog release's missing tracks as wishlist items — the shared step behind "Get album",
/// "Get discography" and a followed artist's new release. Everything downstream (the downloader, the
/// scanner, enrichment, the builder) is the existing wishlist pipeline.
/// <para>
/// The release's tracklist becomes (or reuses) a <see cref="CanonicalAlbum"/> under the same (artist,
/// album) key the library groups on, so the album page shows what is still missing and album completion
/// sees the rows already queued for it and leaves them alone. The release was picked by id from a
/// trusted catalog artist, so no search is involved and <see cref="CanonicalAlbumMatch"/>'s proof is not
/// needed here: there is no "something else" a search could have answered with.
/// </para>
/// <para>
/// That row is the library owner's alone. Canonical albums are instance-wide, and album completion and
/// the album grader act on a fetched one for the library owner, so a release queued for any other
/// account never creates or rewrites one: its tracklist is held only for the call
/// (<see cref="Unshared"/>) and ends up on that account's wishlist items, which carry no canonical id.
/// </para>
/// </summary>
public sealed class ArtistReleaseQueuer(
    MusicHoarderDbContext db,
    IDeezerCatalogService deezer,
    IAlbumCompletionIdentityResolver identityResolver,
    IOptions<MusicEnricherOptions> options,
    ILogger<ArtistReleaseQueuer> logger)
{
    /// <summary>Editions read per release when choosing the biggest tracklist.</summary>
    private const int MaxEditionsRead = 4;

    /// <summary>Tracks whose ISRC is looked up on Deezer when Spotify could not identify them.</summary>
    private const int MaxIsrcLookups = 40;

    /// <summary>Maximum concurrent Deezer catalog requests per queuer operation.</summary>
    private const int DeezerMaxConcurrency = 4;

    /// <summary>Releases prefetched and persisted together per lookahead window in <see cref="QueueBatchAsync"/>.</summary>
    private const int BatchWindowSize = 4;

    /// <param name="artistName">The library's (or the follow's) name for the artist.</param>
    /// <param name="editionIds">The release's catalog ids; the edition with the most tracks is used.</param>
    /// <param name="kind">Singles and EPs skip any track the artist already has on another release.</param>
    /// <param name="trackBudget">At most this many new items; the rest are reported as capped.</param>
    /// <param name="requeueFailed">An explicit request retries this release's failed tracks; a follow does not.</param>
    /// <param name="followedRelease">
    /// The followed release this queues for. The tracks it already records count against
    /// <paramref name="trackBudget"/>, and what this call queues is added to them in the same save as
    /// the items, so a release queued over several checks gets no more than one check could queue.
    /// </param>
    /// <remarks>
    /// The requeued and the new items share the room in the owner's request quota
    /// (<see cref="MemberQuotas"/>), admitted from reading it to saving them.
    /// </remarks>
    public async Task<ReleaseQueueResult> QueueAsync(
        Guid ownerId,
        string artistName,
        IReadOnlyList<string> editionIds,
        ArtistReleaseKinds kind,
        WishlistItemOrigin origin,
        int trackBudget,
        bool requeueFailed,
        CancellationToken ct,
        FollowedArtistRelease? followedRelease = null)
    {
        var detail = await ReadBiggestEditionAsync(editionIds, ct);
        if (detail is null || detail.Tracks.Count == 0 || string.IsNullOrWhiteSpace(detail.Title))
            return ReleaseQueueResult.Failed("The catalog did not return this release's tracklist.");

        var opts = options.Value;
        var now = DateTime.UtcNow;
        var albumArtist = string.IsNullOrWhiteSpace(detail.Artist) ? artistName : detail.Artist!;
        var shared = LibraryOwner.Owns(ownerId);
        var canonical = shared
            ? await UpsertCanonicalAsync(detail, albumArtist, now, ct)
            : Unshared(detail, albumArtist);
        int? canonicalId = shared ? canonical.Id : null;

        var orderedTracks = canonical.Tracks.OrderBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ToList();

        // What the owner has: the album's own tracks (under its album key), and for a single or an EP
        // anything of the artist's by that title — a single is usually a cut of an album already owned.
        var artistSongs = await ArtistSongsAsync(ownerId, artistName, ct);
        var albumKey = canonical.AlbumKey;
        var albumSongs = artistSongs
            .Where(s => TitleNormalizer.NormalizeForSearch(s.Album) == albumKey)
            .Select(s => new OwnedTrackInfo(s.Id, s.MusicBrainzId, s.DiscNumber, s.TrackNumber, s.Title))
            .ToList();
        var matched = AlbumOwnedTrackMatcher.Match(orderedTracks, albumSongs, opts.IdentityTitleThreshold);
        var ownedTitles = kind is ArtistReleaseKinds.Single or ArtistReleaseKinds.Ep
            ? artistSongs.Select(s => TitleNormalizer.NormalizeForSearch(s.Title)).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal)
            : [];

        var trackArtists = detail.Tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.Title))
            .GroupBy(t => TitleNormalizer.NormalizeForSearch(t.Title))
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        string TrackArtist(DeezerAlbumTrackItem? source) =>
            string.IsNullOrWhiteSpace(source?.Artist) ? albumArtist : source!.Artist!;
        orderedTracks = OnThisRelease(orderedTracks, kind, trackArtists);

        // Every item ever created for this release, any status: the per-album tombstones. Without a
        // canonical row to hang them on, they are this account's artist items under the release's title
        // that this release would have queued: the same title by the same track artist. Two artists'
        // singles share a title often enough ("Stay").
        var albumTitle = canonical.DisplayTitle is null ? null : Truncate(canonical.DisplayTitle, 512);
        var ownItems = db.WishlistItems.IgnoreQueryFilters().Where(w => w.OwnerUserId == ownerId);
        List<WishlistItem> existing;
        if (shared)
        {
            existing = await ownItems.Where(w => w.CanonicalAlbumId == canonicalId).ToListAsync(ct);
        }
        else
        {
            var releaseTracks = trackArtists.Values
                .Select(t => ClaimKey(TrackArtist(t), t.Title))
                .OfType<(string, string)>()
                .ToHashSet();
            existing = (await ownItems
                    .Where(w => w.CanonicalAlbumId == null && w.Album == albumTitle
                        && (w.Origin == WishlistItemOrigin.ArtistRequest || w.Origin == WishlistItemOrigin.ArtistMonitor))
                    .ToListAsync(ct))
                .Where(w => ClaimKey(w.Artist, w.Title) is { } key && releaseTracks.Contains(key))
                .ToList();
        }
        var existingKeys = existing
            .Select(w => TitleNormalizer.NormalizeForSearch(w.Title))
            .Where(k => k.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var holder = await QuotaHolder.OfAsync(db, ownerId, ct);
        var trackRoom = Math.Max(0, trackBudget - (followedRelease?.TracksQueued ?? 0));

        // Resolve external catalog metadata (Spotify ids + up to MaxIsrcLookups sequential Deezer
        // lookups) BEFORE taking the per-account request admission lock so slow provider I/O never
        // blocks unrelated imports, retries, or syncs for this member. Pre-check room unlocked so we
        // do not spend provider lookups past what the member's quota can currently hold.
        var previewRoom = await MemberQuotas.RequestsAsync(db, opts, holder, ct);
        var previewRequeues = requeueFailed
            ? Math.Min(
                previewRoom.Remaining,
                existing.Count(w => w.Status == WishlistItemStatus.NotFound
                    || (w.Status == WishlistItemStatus.Failed && w.NextAttemptAtUtc is null)))
            : 0;
        var previewBudget = Math.Min(trackRoom, Math.Max(0, previewRoom.Remaining - previewRequeues));
        Dictionary<int, string> spotifyIds = new();
        Dictionary<string, string> isrcs = new(StringComparer.Ordinal);
        if (previewBudget > 0)
        {
            var previewClaims = await ClaimsAsync(ownerId, ct);
            var previewMissing = new List<(CanonicalAlbumTrack Track, string Artist, string? DeezerId)>();
            foreach (var track in orderedTracks)
            {
                if (previewMissing.Count >= previewBudget) break;
                if (string.IsNullOrWhiteSpace(track.Title)) continue;
                var titleKey = TitleNormalizer.NormalizeForSearch(track.Title);
                if (matched.ContainsKey(track.Id) || (titleKey.Length > 0 && ownedTitles.Contains(titleKey)))
                    continue;
                if (titleKey.Length > 0 && existingKeys.Contains(titleKey))
                    continue;
                var source = trackArtists.GetValueOrDefault(titleKey);
                var trackArtist = TrackArtist(source);
                var deezerId = source?.Id;
                if ((deezerId is not null && previewClaims.DeezerIds.Contains(deezerId))
                    || (ClaimKey(trackArtist, track.Title) is { } claim && previewClaims.Tracks.Contains(claim)))
                    continue;
                previewMissing.Add((track, trackArtist, deezerId));
            }

            if (previewMissing.Count > 0)
            {
                spotifyIds = await ResolveSpotifyIdsAsync(canonical, previewMissing.Select(m => m.Track).ToList(), new HashSet<string>(previewClaims.SpotifyIds, StringComparer.Ordinal), ct);
                isrcs = await ResolveIsrcsAsync(previewMissing.Where(m => !spotifyIds.ContainsKey(m.Track.Id)).Select(m => m.DeezerId), ct);
            }
        }

        using var admission = await MemberQuotas.AdmitRequestsAsync(db, opts, holder, ct);
        var room = admission.Room.Remaining;
        if (followedRelease is not null && admission.Room.Limit is not null
            && db.Entry(followedRelease).IsKeySet
            && await db.Entry(followedRelease).GetDatabaseValuesAsync(ct) is { } persisted)
        {
            followedRelease.TracksQueued = persisted.GetValue<int>(nameof(FollowedArtistRelease.TracksQueued));
            trackRoom = Math.Max(0, trackBudget - followedRelease.TracksQueued);
        }
        int requeued = 0, capped = 0;
        var hitQuota = false;
        List<WishlistItem>? requeuedItems = null;
        if (requeueFailed && existing.Count > 0)
        {
            Dictionary<int, (WishlistItemStatus Status, DateTime? NextAttemptAtUtc)>? fresh = null;
            if (admission.Room.Limit is not null)
            {
                var existingIds = existing.Select(w => w.Id).ToList();
                fresh = await db.WishlistItems
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(w => existingIds.Contains(w.Id))
                    .Select(w => new { w.Id, w.Status, w.NextAttemptAtUtc })
                    .ToDictionaryAsync(w => w.Id, w => (w.Status, w.NextAttemptAtUtc), ct);
            }

            foreach (var item in existing)
            {
                if (fresh is not null)
                {
                    if (!fresh.TryGetValue(item.Id, out var current))
                    {
                        db.Entry(item).State = EntityState.Detached;
                        continue;
                    }

                    var entry = db.Entry(item);
                    entry.Property(w => w.Status).OriginalValue = current.Status;
                    entry.Property(w => w.Status).CurrentValue = current.Status;
                    entry.Property(w => w.Status).IsModified = false;
                    entry.Property(w => w.NextAttemptAtUtc).OriginalValue = current.NextAttemptAtUtc;
                    entry.Property(w => w.NextAttemptAtUtc).CurrentValue = current.NextAttemptAtUtc;
                    entry.Property(w => w.NextAttemptAtUtc).IsModified = false;
                }
                if (item.Status != WishlistItemStatus.NotFound
                    && !(item.Status == WishlistItemStatus.Failed && item.NextAttemptAtUtc is null))
                    continue;
                if (requeued == room)
                {
                    capped++;
                    hitQuota = true;
                    continue;
                }
                item.Requeue(now);
                (requeuedItems ??= []).Add(item);
                requeued++;
            }
        }

        // The preview may predate another admitted request from this owner; sync only rows updated
        // since the last claim snapshot instead of rescanning the owner's entire wishlist.
        var claims = admission.Room.Limit is not null
            ? await SyncClaimsAsync(ownerId, ct)
            : await ClaimsAsync(ownerId, ct);
        if (requeuedItems is not null)
        {
            foreach (var item in requeuedItems)
            {
                if (ClaimKey(item.Artist, item.Title) is { } requeuedClaim)
                    claims.Tracks.Add(requeuedClaim);
            }
        }

        var missing = new List<(CanonicalAlbumTrack Track, string Artist, string? DeezerId)>();
        int alreadyOwned = 0, alreadyQueued = 0;
        foreach (var track in orderedTracks)
        {
            if (string.IsNullOrWhiteSpace(track.Title)) continue;
            var titleKey = TitleNormalizer.NormalizeForSearch(track.Title);
            if (matched.ContainsKey(track.Id) || (titleKey.Length > 0 && ownedTitles.Contains(titleKey)))
            {
                alreadyOwned++;
                continue;
            }

            if (titleKey.Length > 0 && existingKeys.Contains(titleKey))
            {
                alreadyQueued++;
                continue;
            }

            var source = trackArtists.GetValueOrDefault(titleKey);
            var trackArtist = TrackArtist(source);
            var deezerId = source?.Id;
            if ((deezerId is not null && claims.DeezerIds.Contains(deezerId))
                || (ClaimKey(trackArtist, track.Title) is { } claim && claims.Tracks.Contains(claim)))
            {
                alreadyQueued++;
                continue;
            }

            missing.Add((track, trackArtist, deezerId));
        }

        var budget = Math.Min(trackRoom, room - requeued);
        if (missing.Count > budget)
        {
            capped += missing.Count - budget;
            hitQuota |= budget < trackRoom;
            missing = missing.Take(budget).ToList();
        }

        if (missing.Count > 0)
        {
            foreach (var (track, trackArtist, deezerId) in missing)
            {
                if (ClaimKey(trackArtist, track.Title) is { } claim) claims.Tracks.Add(claim);
                var usableDeezerId = deezerId is not null && claims.DeezerIds.Add(deezerId) ? deezerId : null;
                var usableSpotifyId = spotifyIds.TryGetValue(track.Id, out var sid) && claims.SpotifyIds.Add(sid) ? sid : null;
                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = ownerId,
                    WishlistSourceId = null,
                    Origin = origin,
                    CanonicalAlbumId = canonicalId,
                    Title = Truncate(track.Title!, 512),
                    Artist = Truncate(trackArtist, 512),
                    Album = albumTitle,
                    DurationMs = track.DurationMs ?? 0,
                    AlbumArt = canonical.CoverArtUrl is null ? null : Truncate(canonical.CoverArtUrl, 1024),
                    SpotifyTrackId = usableSpotifyId,
                    DeezerTrackId = usableDeezerId,
                    Isrc = usableDeezerId is not null ? isrcs.GetValueOrDefault(usableDeezerId) : null,
                    Status = WishlistItemStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                });
            }
        }

        followedRelease?.TracksQueued += missing.Count;
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Artist release {Artist} - {Album}: queued {Queued}, requeued {Requeued}, owned {Owned}, already queued {AlreadyQueued}, capped {Capped}",
            albumArtist, canonical.DisplayTitle, missing.Count, requeued, alreadyOwned, alreadyQueued, capped);

        return new ReleaseQueueResult(
            canonical.DisplayTitle, canonicalId, missing.Count, requeued, alreadyOwned, alreadyQueued, capped, hitQuota);
    }

    /// <summary>
    /// Queues multiple catalog releases in bounded lookahead windows so Deezer edition fetches and ISRC
    /// lookups execute concurrently (bounded to <see cref="DeezerMaxConcurrency"/>) while canonical album
    /// upserts, existing-wishlist reads, and wishlist persistence are batched per window.
    /// </summary>
    public async Task<ReleaseBatchQueueResult> QueueBatchAsync(
        Guid ownerId,
        string artistName,
        IReadOnlyList<ReleaseQueueRequest> releases,
        WishlistItemOrigin origin,
        int trackBudget,
        bool requeueFailed,
        CancellationToken ct,
        QuotaHolder? knownHolder = null)
    {
        if (releases.Count == 0)
            return new ReleaseBatchQueueResult([], 0);

        var opts = options.Value;
        var shared = LibraryOwner.Owns(ownerId);
        var holder = knownHolder ?? await QuotaHolder.OfAsync(db, ownerId, ct);
        var artistSongs = await ArtistSongsAsync(ownerId, artistName, ct);

        var remainingBudget = Math.Max(0, trackBudget);
        var quotaSpent = false;
        var skipped = 0;
        var results = new List<BatchReleaseQueueItem>(releases.Count);

        for (var windowStart = 0; windowStart < releases.Count; windowStart += BatchWindowSize)
        {
            if (remainingBudget <= 0 || quotaSpent)
            {
                skipped += releases.Count - windowStart;
                break;
            }

            var windowCount = Math.Min(BatchWindowSize, releases.Count - windowStart);

            // Phase A: Prefetch all edition details across this window concurrently (DB-free).
            var editionWork = new List<(int WindowIndex, int EditionSlot, string EditionId)>(windowCount * MaxEditionsRead);
            var editionSlots = new DeezerAlbumDetail?[windowCount][];
            for (var i = 0; i < windowCount; i++)
            {
                var req = releases[windowStart + i];
                if (req.EditionIds is not { Count: > 0 })
                    continue;

                var ids = req.EditionIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.Ordinal)
                    .Take(MaxEditionsRead)
                    .ToList();
                editionSlots[i] = new DeezerAlbumDetail?[ids.Count];
                for (var slot = 0; slot < ids.Count; slot++)
                    editionWork.Add((i, slot, ids[slot]));
            }

            if (editionWork.Count > 0)
            {
                await Parallel.ForEachAsync(
                    editionWork,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = DeezerMaxConcurrency,
                        CancellationToken = ct,
                    },
                    async (work, itemCt) =>
                    {
                        try
                        {
                            editionSlots[work.WindowIndex]![work.EditionSlot] =
                                await deezer.GetAlbumAsync(work.EditionId, itemCt);
                        }
                        catch (Exception ex) when (ex is HttpRequestException or ProviderRateLimitedException)
                        {
                            // An edition that cannot be read whole is passed over, never queued in part.
                        }
                    });
            }

            var windowEntries = new WindowEntry[windowCount];
            var validEntries = new List<WindowEntry>(windowCount);
            for (var i = 0; i < windowCount; i++)
            {
                var req = releases[windowStart + i];
                if (req.EditionIds is not { Count: > 0 })
                {
                    windowEntries[i] = WindowEntry.Failed(req, ReleaseQueueResult.Failed("No edition ids."));
                    continue;
                }

                var detail = SelectBiggestEdition(editionSlots[i]);
                if (detail is null || detail.Tracks.Count == 0 || string.IsNullOrWhiteSpace(detail.Title))
                {
                    windowEntries[i] = WindowEntry.Failed(
                        req, ReleaseQueueResult.Failed("The catalog did not return this release's tracklist."));
                    continue;
                }

                var albumArtist = string.IsNullOrWhiteSpace(detail.Artist) ? artistName : detail.Artist!;
                var entry = WindowEntry.Valid(req, detail, albumArtist);
                windowEntries[i] = entry;
                validEntries.Add(entry);
            }

            if (validEntries.Count == 0)
            {
                foreach (var entry in windowEntries)
                    results.Add(new BatchReleaseQueueItem(entry.Request.Key, entry.ErrorResult!));
                continue;
            }

            // Phase B: Batch-load and upsert CanonicalAlbums once for the window (single-threaded EF Core).
            var now = DateTime.UtcNow;
            if (shared)
            {
                var artistKeys = validEntries.Select(e => e.ArtistKey).Distinct(StringComparer.Ordinal).ToList();
                var albumKeys = validEntries.Select(e => e.AlbumKey).Distinct(StringComparer.Ordinal).ToList();
                var loadedCanonicals = await db.CanonicalAlbums
                    .Include(a => a.Tracks)
                    .Where(a => artistKeys.Contains(a.ArtistKey) && albumKeys.Contains(a.AlbumKey))
                    .ToListAsync(ct);

                var canonicalByKey = new Dictionary<(string ArtistKey, string AlbumKey), CanonicalAlbum>();
                foreach (var row in loadedCanonicals)
                    canonicalByKey[(row.ArtistKey, row.AlbumKey)] = row;

                var anyCanonicalDirty = false;
                foreach (var entry in validEntries)
                {
                    var key = (entry.ArtistKey, entry.AlbumKey);
                    canonicalByKey.TryGetValue(key, out var row);
                    if (row is { Status: CanonicalAlbumStatus.Fetched } && row.Tracks.Count >= entry.Detail!.Tracks.Count)
                    {
                        entry.Canonical = row;
                        continue;
                    }

                    if (row is null)
                    {
                        row = new CanonicalAlbum { ArtistKey = entry.ArtistKey, AlbumKey = entry.AlbumKey };
                        db.CanonicalAlbums.Add(row);
                    }
                    else
                    {
                        if (row.Id != 0)
                            db.CanonicalAlbumTracks.RemoveRange(row.Tracks);
                        row.Tracks.Clear();
                    }

                    PopulateCanonical(row, entry.Detail!, entry.AlbumArtist, now);
                    canonicalByKey[key] = row;
                    entry.Canonical = row;
                    anyCanonicalDirty = true;
                }

                if (anyCanonicalDirty)
                    await db.SaveChangesAsync(ct);

                foreach (var entry in validEntries)
                    entry.CanonicalId = entry.Canonical!.Id;
            }
            else
            {
                foreach (var entry in validEntries)
                {
                    entry.Canonical = Unshared(entry.Detail!, entry.AlbumArtist);
                    entry.CanonicalId = null;
                }
            }

            // Phase C: Batch-load existing WishlistItems across the window and compute in-memory owned matches.
            foreach (var entry in validEntries)
            {
                var canonical = entry.Canonical!;
                entry.OrderedTracks = canonical.Tracks.OrderBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ToList();
                var albumKey = canonical.AlbumKey;
                var albumSongs = artistSongs
                    .Where(s => TitleNormalizer.NormalizeForSearch(s.Album) == albumKey)
                    .Select(s => new OwnedTrackInfo(s.Id, s.MusicBrainzId, s.DiscNumber, s.TrackNumber, s.Title))
                    .ToList();
                entry.Matched = AlbumOwnedTrackMatcher.Match(entry.OrderedTracks, albumSongs, opts.IdentityTitleThreshold);
                entry.OwnedTitles = entry.Request.Kind is ArtistReleaseKinds.Single or ArtistReleaseKinds.Ep
                    ? artistSongs.Select(s => TitleNormalizer.NormalizeForSearch(s.Title)).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal)
                    : [];
                entry.TrackArtists = entry.Detail!.Tracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.Title))
                    .GroupBy(t => TitleNormalizer.NormalizeForSearch(t.Title))
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                entry.OrderedTracks = OnThisRelease(entry.OrderedTracks, entry.Request.Kind, entry.TrackArtists);
                entry.AlbumTitle = canonical.DisplayTitle is null ? null : Truncate(canonical.DisplayTitle, 512);
            }

            var ownItems = db.WishlistItems.IgnoreQueryFilters().Where(w => w.OwnerUserId == ownerId);
            if (shared)
            {
                var canonicalIds = validEntries.Select(e => e.CanonicalId!.Value).Distinct().ToList();
                var windowExisting = await ownItems
                    .Where(w => w.CanonicalAlbumId != null && canonicalIds.Contains(w.CanonicalAlbumId.Value))
                    .ToListAsync(ct);
                var byCanonical = windowExisting
                    .GroupBy(w => w.CanonicalAlbumId!.Value)
                    .ToDictionary(g => g.Key, g => g.ToList());
                foreach (var entry in validEntries)
                    entry.Existing = byCanonical.TryGetValue(entry.CanonicalId!.Value, out var list) ? list : [];
            }
            else
            {
                var albumTitles = validEntries
                    .Select(e => e.AlbumTitle)
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var windowExisting = albumTitles.Count > 0
                    ? await ownItems
                        .Where(w => w.CanonicalAlbumId == null
                            && w.Album != null && albumTitles.Contains(w.Album)
                            && (w.Origin == WishlistItemOrigin.ArtistRequest || w.Origin == WishlistItemOrigin.ArtistMonitor))
                        .ToListAsync(ct)
                    : [];
                foreach (var entry in validEntries)
                {
                    var releaseTracks = entry.TrackArtists.Values
                        .Select(t => ClaimKey(entry.TrackArtist(t), t.Title))
                        .OfType<(string, string)>()
                        .ToHashSet();
                    entry.Existing = windowExisting
                        .Where(w => string.Equals(w.Album, entry.AlbumTitle, StringComparison.Ordinal)
                            && ClaimKey(w.Artist, w.Title) is { } key && releaseTracks.Contains(key))
                        .ToList();
                }
            }

            foreach (var entry in validEntries)
            {
                entry.ExistingKeys = entry.Existing
                    .Select(w => TitleNormalizer.NormalizeForSearch(w.Title))
                    .Where(k => k.Length > 0)
                    .ToHashSet(StringComparer.Ordinal);
            }

            // Phase D: Unlocked metadata preview + Spotify ID resolution + concurrent Deezer ISRC lookups.
            var previewRoom = await MemberQuotas.RequestsAsync(db, opts, holder, ct);
            var baseClaims = await ClaimsAsync(ownerId, ct);
            var previewBudgetLeft = remainingBudget;
            var previewQuotaLeft = previewRoom.Remaining;
            var previewTracks = new HashSet<(string, string)>(baseClaims.Tracks);
            var previewDeezerIds = new HashSet<string>(baseClaims.DeezerIds, StringComparer.Ordinal);
            var previewSpotifyIds = new HashSet<string>(baseClaims.SpotifyIds, StringComparer.Ordinal);
            var windowIsrcIds = new List<string>();
            var windowIsrcSet = new HashSet<string>(StringComparer.Ordinal);

            foreach (var entry in validEntries)
            {
                if (previewBudgetLeft <= 0 || previewQuotaLeft <= 0)
                    continue;

                var previewRequeues = requeueFailed
                    ? Math.Min(
                        previewQuotaLeft,
                        entry.Existing.Count(w => w.Status == WishlistItemStatus.NotFound
                            || (w.Status == WishlistItemStatus.Failed && w.NextAttemptAtUtc is null)))
                    : 0;
                previewQuotaLeft -= previewRequeues;
                var releasePreviewBudget = Math.Min(previewBudgetLeft, Math.Max(0, previewQuotaLeft));
                if (releasePreviewBudget <= 0)
                    continue;

                var previewMissing = new List<(CanonicalAlbumTrack Track, string Artist, string? DeezerId)>();
                foreach (var track in entry.OrderedTracks)
                {
                    if (previewMissing.Count >= releasePreviewBudget) break;
                    if (string.IsNullOrWhiteSpace(track.Title)) continue;
                    var titleKey = TitleNormalizer.NormalizeForSearch(track.Title);
                    if (entry.Matched.ContainsKey(track.Id) || (titleKey.Length > 0 && entry.OwnedTitles.Contains(titleKey)))
                        continue;
                    if (titleKey.Length > 0 && entry.ExistingKeys.Contains(titleKey))
                        continue;
                    var source = entry.TrackArtists.GetValueOrDefault(titleKey);
                    var trackArtist = entry.TrackArtist(source);
                    var deezerId = source?.Id;
                    if ((deezerId is not null && previewDeezerIds.Contains(deezerId))
                        || (ClaimKey(trackArtist, track.Title) is { } claim && previewTracks.Contains(claim)))
                        continue;

                    previewMissing.Add((track, trackArtist, deezerId));
                    if (ClaimKey(trackArtist, track.Title) is { } claimed) previewTracks.Add(claimed);
                    if (deezerId is not null) previewDeezerIds.Add(deezerId);
                }

                previewBudgetLeft -= previewMissing.Count;
                previewQuotaLeft -= previewMissing.Count;

                if (previewMissing.Count == 0)
                    continue;

                // SpotifyAlbumCompletionIdentityResolver reads db.SpotifySettings, so keep Spotify lookups
                // sequential outside Parallel.ForEachAsync (and still before acquiring the admission lock).
                entry.SpotifyIds = await ResolveSpotifyIdsAsync(
                    entry.Canonical!, previewMissing.Select(m => m.Track).ToList(), previewSpotifyIds, ct);

                var releaseIsrcCount = 0;
                foreach (var m in previewMissing)
                {
                    if (entry.SpotifyIds.ContainsKey(m.Track.Id) || m.DeezerId is null)
                        continue;
                    if (releaseIsrcCount >= MaxIsrcLookups)
                        break;
                    releaseIsrcCount++;
                    if (windowIsrcSet.Add(m.DeezerId))
                        windowIsrcIds.Add(m.DeezerId);
                }
            }

            var windowIsrcs = windowIsrcIds.Count > 0
                ? await ResolveIsrcsCoreAsync(windowIsrcIds, ct)
                : new Dictionary<string, string>(StringComparer.Ordinal);

            // Phase E: Acquire the per-account admission lock once for the window and persist in one SaveChangesAsync.
            using var admission = await MemberQuotas.AdmitRequestsAsync(db, opts, holder, ct);
            var room = admission.Room.Remaining;

            if (requeueFailed && admission.Room.Limit is not null)
            {
                var uniqueExisting = new Dictionary<int, WishlistItem>();
                foreach (var item in validEntries.SelectMany(e => e.Existing))
                    uniqueExisting.TryAdd(item.Id, item);

                if (uniqueExisting.Count > 0)
                {
                    var existingIds = uniqueExisting.Keys.ToList();
                    var fresh = await db.WishlistItems
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(w => existingIds.Contains(w.Id))
                        .Select(w => new { w.Id, w.Status, w.NextAttemptAtUtc })
                        .ToDictionaryAsync(w => w.Id, w => (w.Status, w.NextAttemptAtUtc), ct);

                    foreach (var (id, item) in uniqueExisting)
                    {
                        if (!fresh.TryGetValue(id, out var current))
                        {
                            db.Entry(item).State = EntityState.Detached;
                            continue;
                        }

                        var tracked = db.Entry(item);
                        tracked.Property(w => w.Status).OriginalValue = current.Status;
                        tracked.Property(w => w.Status).CurrentValue = current.Status;
                        tracked.Property(w => w.Status).IsModified = false;
                        tracked.Property(w => w.NextAttemptAtUtc).OriginalValue = current.NextAttemptAtUtc;
                        tracked.Property(w => w.NextAttemptAtUtc).CurrentValue = current.NextAttemptAtUtc;
                        tracked.Property(w => w.NextAttemptAtUtc).IsModified = false;
                    }
                }
            }

            var claims = admission.Room.Limit is not null
                ? await SyncClaimsAsync(ownerId, ct)
                : await ClaimsAsync(ownerId, ct);

            var windowHasWrites = false;
            foreach (var entry in windowEntries)
            {
                if (remainingBudget <= 0 || quotaSpent)
                {
                    skipped++;
                    continue;
                }

                if (entry.ErrorResult is { } error)
                {
                    results.Add(new BatchReleaseQueueItem(entry.Request.Key, error));
                    continue;
                }

                int requeued = 0, capped = 0;
                var hitQuota = false;
                if (requeueFailed && entry.Existing.Count > 0)
                {
                    foreach (var item in entry.Existing)
                    {
                        if (db.Entry(item).State == EntityState.Detached)
                            continue;
                        if (item.Status != WishlistItemStatus.NotFound
                            && !(item.Status == WishlistItemStatus.Failed && item.NextAttemptAtUtc is null))
                            continue;
                        if (requeued == room)
                        {
                            capped++;
                            hitQuota = true;
                            continue;
                        }
                        item.Requeue(now);
                        if (ClaimKey(item.Artist, item.Title) is { } requeuedClaim)
                            claims.Tracks.Add(requeuedClaim);
                        requeued++;
                    }
                }

                room -= requeued;

                var missing = new List<(CanonicalAlbumTrack Track, string Artist, string? DeezerId)>();
                int alreadyOwned = 0, alreadyQueued = 0;
                foreach (var track in entry.OrderedTracks)
                {
                    if (string.IsNullOrWhiteSpace(track.Title)) continue;
                    var titleKey = TitleNormalizer.NormalizeForSearch(track.Title);
                    if (entry.Matched.ContainsKey(track.Id) || (titleKey.Length > 0 && entry.OwnedTitles.Contains(titleKey)))
                    {
                        alreadyOwned++;
                        continue;
                    }

                    if (titleKey.Length > 0 && entry.ExistingKeys.Contains(titleKey))
                    {
                        alreadyQueued++;
                        continue;
                    }

                    var source = entry.TrackArtists.GetValueOrDefault(titleKey);
                    var trackArtist = entry.TrackArtist(source);
                    var deezerId = source?.Id;
                    if ((deezerId is not null && claims.DeezerIds.Contains(deezerId))
                        || (ClaimKey(trackArtist, track.Title) is { } claim && claims.Tracks.Contains(claim)))
                    {
                        alreadyQueued++;
                        continue;
                    }

                    missing.Add((track, trackArtist, deezerId));
                }

                var releaseBudget = Math.Min(remainingBudget, room);
                if (missing.Count > releaseBudget)
                {
                    capped += missing.Count - releaseBudget;
                    hitQuota |= releaseBudget < remainingBudget;
                    missing = missing.Take(releaseBudget).ToList();
                }

                if (missing.Count > 0)
                {
                    foreach (var (track, trackArtist, deezerId) in missing)
                    {
                        if (ClaimKey(trackArtist, track.Title) is { } claim) claims.Tracks.Add(claim);
                        var usableDeezerId = deezerId is not null && claims.DeezerIds.Add(deezerId) ? deezerId : null;
                        var usableSpotifyId = entry.SpotifyIds.TryGetValue(track.Id, out var sid) && claims.SpotifyIds.Add(sid) ? sid : null;
                        db.WishlistItems.Add(new WishlistItem
                        {
                            OwnerUserId = ownerId,
                            WishlistSourceId = null,
                            Origin = origin,
                            CanonicalAlbumId = entry.CanonicalId,
                            Title = Truncate(track.Title!, 512),
                            Artist = Truncate(trackArtist, 512),
                            Album = entry.AlbumTitle,
                            DurationMs = track.DurationMs ?? 0,
                            AlbumArt = entry.Canonical!.CoverArtUrl is null ? null : Truncate(entry.Canonical.CoverArtUrl, 1024),
                            SpotifyTrackId = usableSpotifyId,
                            DeezerTrackId = usableDeezerId,
                            Isrc = usableDeezerId is not null ? windowIsrcs.GetValueOrDefault(usableDeezerId) : null,
                            Status = WishlistItemStatus.Pending,
                            CreatedAtUtc = now,
                            UpdatedAtUtc = now,
                        });
                    }
                }

                if (requeued > 0 || missing.Count > 0)
                    windowHasWrites = true;

                room -= missing.Count;
                remainingBudget -= missing.Count;
                quotaSpent |= hitQuota;

                logger.LogInformation(
                    "Artist release {Artist} - {Album}: queued {Queued}, requeued {Requeued}, owned {Owned}, already queued {AlreadyQueued}, capped {Capped}",
                    entry.AlbumArtist, entry.Canonical!.DisplayTitle, missing.Count, requeued, alreadyOwned, alreadyQueued, capped);

                results.Add(new BatchReleaseQueueItem(
                    entry.Request.Key,
                    new ReleaseQueueResult(
                        entry.Canonical.DisplayTitle, entry.CanonicalId, missing.Count, requeued,
                        alreadyOwned, alreadyQueued, capped, hitQuota)));
            }

            if (windowHasWrites)
                await db.SaveChangesAsync(ct);
        }

        return new ReleaseBatchQueueResult(results, skipped);
    }

    private sealed class WindowEntry
    {
        public required ReleaseQueueRequest Request { get; init; }
        public ReleaseQueueResult? ErrorResult { get; init; }
        public DeezerAlbumDetail? Detail { get; init; }
        public string AlbumArtist { get; init; } = "";
        public string ArtistKey { get; init; } = "";
        public string AlbumKey { get; init; } = "";
        public CanonicalAlbum? Canonical { get; set; }
        public int? CanonicalId { get; set; }
        public List<CanonicalAlbumTrack> OrderedTracks { get; set; } = [];
        public Dictionary<int, int> Matched { get; set; } = new();
        public HashSet<string> OwnedTitles { get; set; } = [];
        public Dictionary<string, DeezerAlbumTrackItem> TrackArtists { get; set; } = new(StringComparer.Ordinal);
        public string? AlbumTitle { get; set; }
        public List<WishlistItem> Existing { get; set; } = [];
        public HashSet<string> ExistingKeys { get; set; } = [];
        public Dictionary<int, string> SpotifyIds { get; set; } = new();

        public string TrackArtist(DeezerAlbumTrackItem? source) =>
            string.IsNullOrWhiteSpace(source?.Artist) ? AlbumArtist : source!.Artist!;

        public static WindowEntry Failed(ReleaseQueueRequest request, ReleaseQueueResult error) =>
            new() { Request = request, ErrorResult = error };

        public static WindowEntry Valid(ReleaseQueueRequest request, DeezerAlbumDetail detail, string albumArtist) =>
            new()
            {
                Request = request,
                Detail = detail,
                AlbumArtist = albumArtist,
                ArtistKey = TitleNormalizer.NormalizeForSearch(albumArtist),
                AlbumKey = TitleNormalizer.NormalizeForSearch(detail.Title),
            };
    }

    /// <summary>
    /// The release in the canonical album's shape, for the matching below, and never saved. Its tracks
    /// are numbered so the matcher and the identity resolver can name them.
    /// </summary>
    private static CanonicalAlbum Unshared(DeezerAlbumDetail detail, string albumArtist)
    {
        var album = new CanonicalAlbum
        {
            ArtistKey = TitleNormalizer.NormalizeForSearch(albumArtist),
            AlbumKey = TitleNormalizer.NormalizeForSearch(detail.Title),
            DisplayTitle = detail.Title,
            DisplayArtist = albumArtist,
            Year = detail.Year,
            CoverArtUrl = detail.CoverUrl,
        };
        foreach (var (track, index) in detail.Tracks.Select((t, i) => (t, i)))
        {
            album.Tracks.Add(new CanonicalAlbumTrack
            {
                Id = index + 1,
                DiscNumber = track.DiscNumber,
                TrackNumber = track.TrackNumber,
                Title = track.Title,
                DurationMs = track.DurationMs > 0 ? track.DurationMs : null,
            });
        }
        return album;
    }

    internal async Task<DeezerAlbumDetail?> ReadBiggestEditionAsync(IReadOnlyList<string> editionIds, CancellationToken ct)
    {
        var ids = editionIds
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxEditionsRead)
            .ToList();
        if (ids.Count == 0)
            return null;

        var details = new DeezerAlbumDetail?[ids.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, ids.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = DeezerMaxConcurrency,
                CancellationToken = ct,
            },
            async (slot, itemCt) =>
            {
                try
                {
                    details[slot] = await deezer.GetAlbumAsync(ids[slot], itemCt);
                }
                catch (Exception ex) when (ex is HttpRequestException or ProviderRateLimitedException)
                {
                    // An edition that cannot be read whole is passed over, never queued in part.
                }
            });

        return SelectBiggestEdition(details);
    }

    /// <summary>
    /// A title-track single shares its canonical row with the album of that name, which holds every album
    /// track. A single or an EP asks only for its own.
    /// </summary>
    private static List<CanonicalAlbumTrack> OnThisRelease(
        List<CanonicalAlbumTrack> tracks, ArtistReleaseKinds kind, Dictionary<string, DeezerAlbumTrackItem> releaseTracks) =>
        kind is ArtistReleaseKinds.Single or ArtistReleaseKinds.Ep
            ? tracks.Where(t => releaseTracks.ContainsKey(TitleNormalizer.NormalizeForSearch(t.Title))).ToList()
            : tracks;

    private static DeezerAlbumDetail? SelectBiggestEdition(DeezerAlbumDetail?[]? details)
    {
        if (details is null)
            return null;

        DeezerAlbumDetail? best = null;
        foreach (var detail in details)
        {
            if (detail is not null && (best is null || detail.Tracks.Count > best.Tracks.Count))
                best = detail;
        }

        return best;
    }

    /// <summary>
    /// The release as a canonical album under the library's (artist, album) key. A row already reconciled
    /// from several providers is kept unless this edition is bigger — then the edition asked for wins,
    /// because a deluxe request must not be cut down to the standard tracklist.
    /// </summary>
    private async Task<CanonicalAlbum> UpsertCanonicalAsync(
        DeezerAlbumDetail detail, string albumArtist, DateTime now, CancellationToken ct)
    {
        var artistKey = TitleNormalizer.NormalizeForSearch(albumArtist);
        var albumKey = TitleNormalizer.NormalizeForSearch(detail.Title);
        var row = await db.CanonicalAlbums
            .Include(a => a.Tracks)
            .FirstOrDefaultAsync(a => a.ArtistKey == artistKey && a.AlbumKey == albumKey, ct);

        if (row is { Status: CanonicalAlbumStatus.Fetched } && row.Tracks.Count >= detail.Tracks.Count)
            return row;

        if (row is null)
        {
            row = new CanonicalAlbum { ArtistKey = artistKey, AlbumKey = albumKey };
            db.CanonicalAlbums.Add(row);
        }
        else
        {
            db.CanonicalAlbumTracks.RemoveRange(row.Tracks);
            row.Tracks.Clear();
        }

        PopulateCanonical(row, detail, albumArtist, now);

        // The tracks need their ids before the matcher can pair them with owned songs.
        await db.SaveChangesAsync(ct);
        return row;
    }

    private static void PopulateCanonical(CanonicalAlbum row, DeezerAlbumDetail detail, string albumArtist, DateTime now)
    {
        row.DisplayTitle = detail.Title;
        row.DisplayArtist = albumArtist;
        row.Year = detail.Year;
        row.CoverArtUrl = detail.CoverUrl;
        row.ResolvedTrackCount = detail.Tracks.Count;
        row.TrackCountContested = false;
        row.SourcesJson = CanonicalAlbumSources.Serialize(
            [new AlbumTracklistReconciler.ReconciledSource(EnrichmentProvider.Deezer, detail.Id, detail.Tracks.Count, true)]);
        row.Status = CanonicalAlbumStatus.Fetched;
        row.FetchedAtUtc = now;
        row.NextRetryAfterUtc = null;

        foreach (var t in detail.Tracks)
        {
            row.Tracks.Add(new CanonicalAlbumTrack
            {
                DiscNumber = t.DiscNumber,
                TrackNumber = t.TrackNumber,
                Title = t.Title,
                DurationMs = t.DurationMs > 0 ? t.DurationMs : null,
                CorroboratingProviders = nameof(EnrichmentProvider.Deezer),
                CorroborationCount = 1,
            });
        }
    }

    // "Get discography" and a monitor pass queue many releases through one (scoped) queuer. The
    // artist's songs and the owner's claims are the same for each, so they are read once and reused.
    // The claim sets stay true across releases because each queued track is added to them as it is
    // made, and quota-limited accounts incrementally merge only rows updated since the last sync.
    private (Guid Owner, string Artist, List<ArtistSongFacts> Songs)? _songs;
    private (Guid Owner, Claims Claims, DateTime SyncedAtUtc)? _claims;

    private async Task<List<ArtistSongFacts>> ArtistSongsAsync(Guid ownerId, string artistName, CancellationToken ct)
    {
        if (_songs is { } cached && cached.Owner == ownerId && cached.Artist == artistName)
            return cached.Songs;
        var songs = await ArtistSongs.LoadAsync(
            db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == ownerId), artistName, ct);
        _songs = (ownerId, artistName, songs);
        return songs;
    }

    private async Task<Claims> ClaimsAsync(Guid ownerId, CancellationToken ct)
    {
        if (_claims is { } cached && cached.Owner == ownerId)
            return cached.Claims;
        var syncedAtUtc = DateTime.UtcNow;
        var claims = await LoadClaimsAsync(ownerId, ct);
        _claims = (ownerId, claims, syncedAtUtc);
        return claims;
    }

    private async Task<Claims> SyncClaimsAsync(Guid ownerId, CancellationToken ct)
    {
        if (_claims is not { } cached || cached.Owner != ownerId)
            return await ClaimsAsync(ownerId, ct);

        var nextSyncUtc = DateTime.UtcNow;
        var updatedRows = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.OwnerUserId == ownerId && w.UpdatedAtUtc >= cached.SyncedAtUtc)
            .Select(w => new ClaimRow(w.Artist, w.Title, w.Status, w.NextAttemptAtUtc, w.SpotifyTrackId, w.DeezerTrackId))
            .ToListAsync(ct);

        MergeClaims(cached.Claims, updatedRows);
        _claims = (ownerId, cached.Claims, nextSyncUtc);
        return cached.Claims;
    }

    private sealed record Claims(HashSet<(string, string)> Tracks, HashSet<string> SpotifyIds, HashSet<string> DeezerIds);

    private sealed record ClaimRow(
        string Artist,
        string Title,
        WishlistItemStatus Status,
        DateTime? NextAttemptAtUtc,
        string? SpotifyTrackId,
        string? DeezerTrackId);

    private async Task<Claims> LoadClaimsAsync(Guid ownerId, CancellationToken ct)
    {
        var rows = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.OwnerUserId == ownerId)
            .Select(w => new ClaimRow(w.Artist, w.Title, w.Status, w.NextAttemptAtUtc, w.SpotifyTrackId, w.DeezerTrackId))
            .ToListAsync(ct);

        var claims = new Claims(new(), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        MergeClaims(claims, rows);
        return claims;
    }

    private static void MergeClaims(Claims claims, List<ClaimRow> rows)
    {
        foreach (var row in rows)
        {
            // Both unique indexes hold whatever the status, so every id is spoken for.
            if (row.SpotifyTrackId is not null) claims.SpotifyIds.Add(row.SpotifyTrackId);
            if (row.DeezerTrackId is not null) claims.DeezerIds.Add(row.DeezerTrackId);

            var inFlight = row.Status != WishlistItemStatus.NotFound
                && (row.Status != WishlistItemStatus.Failed || row.NextAttemptAtUtc != null);
            if (inFlight && ClaimKey(row.Artist, row.Title) is { } key) claims.Tracks.Add(key);
        }
    }

    /// <summary>Spotify ids for the lossless provider, minus any id another wishlist row already holds.</summary>
    private async Task<Dictionary<int, string>> ResolveSpotifyIdsAsync(
        CanonicalAlbum canonical, IReadOnlyList<CanonicalAlbumTrack> tracks, HashSet<string> claimed, CancellationToken ct)
    {
        IReadOnlyDictionary<int, string> resolved;
        try
        {
            resolved = await identityResolver.ResolveSpotifyTrackIdsAsync(canonical, tracks, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not resolve Spotify ids for {Album}", canonical.DisplayTitle);
            return [];
        }

        var usable = new Dictionary<int, string>(resolved.Count);
        foreach (var (trackId, spotifyId) in resolved)
        {
            if (claimed.Add(spotifyId)) usable[trackId] = spotifyId;
        }

        return usable;
    }

    /// <summary>
    /// The ISRC of each Deezer track Spotify could not identify — the lossless provider can still find
    /// a source from it. Bounded; a track past the bound simply falls through to the provider chain.
    /// </summary>
    internal Task<Dictionary<string, string>> ResolveIsrcsAsync(IEnumerable<string?> deezerIds, CancellationToken ct)
    {
        var ids = deezerIds
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(MaxIsrcLookups)
            .ToList();
        return ResolveIsrcsCoreAsync(ids, ct);
    }

    private async Task<Dictionary<string, string>> ResolveIsrcsCoreAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return found;

        var resolved = new string?[ids.Count];
        using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, ids.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = DeezerMaxConcurrency,
                    CancellationToken = lookupCts.Token,
                },
                async (slot, itemCt) =>
                {
                    var id = ids[slot];
                    try
                    {
                        var track = await deezer.LookupByIdAsync(id, itemCt);
                        if (!string.IsNullOrWhiteSpace(track?.Isrc))
                            resolved[slot] = track!.Isrc!;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Cancelled because another concurrent lookup hit a provider outage error.
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogDebug(ex, "Deezer ISRC lookup failed for track {Id}", id);
                        await lookupCts.CancelAsync();
                    }
                });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Expected when lookupCts cancels remaining lookups after a provider outage error.
        }

        for (var i = 0; i < ids.Count; i++)
        {
            if (resolved[i] is { } isrc)
                found[ids[i]] = isrc;
        }

        return found;
    }

    private static (string, string)? ClaimKey(string? artist, string? title)
    {
        var a = TitleNormalizer.NormalizeForSearch(artist);
        var t = TitleNormalizer.NormalizeForSearch(title);
        return a.Length == 0 || t.Length == 0 ? null : (a, t);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
