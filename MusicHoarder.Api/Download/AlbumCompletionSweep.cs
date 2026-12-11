using MusicHoarder.Api.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Download;

/// <summary>
/// What one pass of album completion did. Returned rather than logged-and-forgotten because the
/// owner needs an answer the moment they turn the feature on: with a threshold of one owned track
/// and a per-pass cap, "queued nothing" is a perfectly normal outcome, and without saying *why* it
/// is indistinguishable from the feature being broken.
/// </summary>
/// <param name="IdleReason">
/// Set when the pass stopped before examining anything — one of the <c>Idle*</c> constants. Null
/// when the sweep genuinely ran, even if it queued nothing.
/// </param>
public readonly record struct AlbumCompletionSweepResult(
    int AlbumsExamined,
    int TracksQueued,
    int AlbumsFilled,
    int AlbumsSkipped,
    int AlbumsAlreadyComplete,
    string? IdleReason = null)
{
    /// <summary>The wishlist downloader is off, so queueing tracks nothing will fetch is pointless.</summary>
    public const string IdleDownloadsDisabled = "downloads-disabled";

    /// <summary>Album completion itself is switched off.</summary>
    public const string IdleDisabled = "disabled";

    /// <summary>Enough album-fill items are still pending; discovery waits for the downloader to catch up.</summary>
    public const string IdleAtPendingCeiling = "at-pending-ceiling";

    /// <summary>No album is due for a look — everything eligible has been swept recently.</summary>
    public const string IdleNoCandidates = "no-candidates";

    /// <summary>Nothing in the library has a reconciled canonical tracklist to compare against yet.</summary>
    public const string IdleNoCanonicalAlbums = "no-canonical-albums";

    /// <summary>There is no music to complete albums for.</summary>
    public const string IdleLibraryEmpty = "library-empty";

    public static AlbumCompletionSweepResult Idle(string reason) => new(0, 0, 0, 0, 0, reason);
}

/// <summary>
/// One pass of album completion: for each album the owner already holds part of, compare what they
/// have against the reconciled <see cref="CanonicalAlbum"/> tracklist and queue the missing tracks as
/// <see cref="WishlistItemOrigin.AlbumCompletion"/> wishlist items. Everything downstream — the
/// downloader, the staging directory, the scanner, enrichment, the builder — is the existing wishlist
/// pipeline, unchanged.
/// <para>
/// An album is filled only when one of its owned tracks may start a fill
/// (<see cref="AlbumCompletionEligibility.StartsFill"/>). A track a subscribed playlist brought in does
/// not, until it is liked; it still counts as owned, so it is never downloaded a second time.
/// </para>
/// <para>
/// Each queued track is handed to <see cref="IAlbumCompletionIdentityResolver"/> first: a canonical
/// track carries no streaming id, and without one the lossless provider cannot acquire it and the fill
/// silently degrades to the yt-dlp floor.
/// </para>
/// <para>
/// The threshold is one owned track, so the candidate set is effectively the whole library. Three
/// independent throttles keep that from becoming a flood: a per-sweep album cap, a per-album track
/// cap, and — the one that actually matters — a ceiling on pending album-completion items, which
/// bounds the queue against the downloader's real throughput rather than against wall-clock.
/// </para>
/// </summary>
public class AlbumCompletionSweep(
    MusicHoarderDbContext db,
    IOwnerLookupService ownerLookup,
    IRuntimeSettingsService runtimeSettings,
    IAlbumCompletionIdentityResolver identityResolver,
    IOptions<MusicEnricherOptions> options,
    IOptions<SyncOptions> syncOptions,
    ILogger<AlbumCompletionSweep> logger,
    IProviderRegistry? providerRegistry = null)
{
    /// <summary>Owned-song fields the sweep needs, projected before grouping.</summary>
    private sealed record SongRow(
        int Id,
        string NormalizedArtistKey,
        string NormalizedAlbumKey,
        string? AlbumArtist,
        string? Artist,
        string? Album,
        string? MusicBrainzId,
        int? DiscNumber,
        int? TrackNumber,
        string? Title,
        bool IsCompilation,
        string? ReleaseTypes,
        EnrichmentStatus EnrichmentStatus,
        string SourcePath,
        string? SpotifyId,
        SongAcquisitionIntent Intent,
        DateTime? LikedAtUtc);

    internal sealed record DueAlbumKey(int Id, string ArtistKey, string AlbumKey);

    /// <summary>Queues the missing tracks of eligible albums and reports what it decided.</summary>
    public async Task<AlbumCompletionSweepResult> SweepAsync(CancellationToken ct)
    {
        var opts = options.Value;

        // Album completion rides the wishlist downloader, so it is meaningless without one. The
        // owner-facing on/off is the runtime overlay (config supplies its default), matching how
        // AutoDownloadWishlist works — so the Settings toggle takes effect without a redeploy.
        if (!opts.EnableWishlistDownloads || (providerRegistry is not null
            && !await providerRegistry.HasAnyEnabledAsync(ProviderCategory.Download, ct)))
            return AlbumCompletionSweepResult.Idle(AlbumCompletionSweepResult.IdleDownloadsDisabled);

        var effective = await runtimeSettings.GetAsync(ct);
        if (!effective.AlbumCompletionEnabled)
            return AlbumCompletionSweepResult.Idle(AlbumCompletionSweepResult.IdleDisabled);

        var ownerId = ownerLookup.OwnerUserId;

        // Backpressure first, before any query work: while the downloader is still chewing through the
        // last batch there is nothing useful to discover.
        if (opts.AlbumCompletionMaxPendingItems > 0)
        {
            var pending = await db.WishlistItems
                .IgnoreQueryFilters()
                .CountAsync(w => w.OwnerUserId == ownerId
                    && w.Origin == WishlistItemOrigin.AlbumCompletion
                    && w.Status == WishlistItemStatus.Pending, ct);
            if (pending >= opts.AlbumCompletionMaxPendingItems)
            {
                logger.LogDebug(
                    "Album completion idle: {Pending} pending item(s) already at the {Max} ceiling",
                    pending, opts.AlbumCompletionMaxPendingItems);
                return AlbumCompletionSweepResult.Idle(AlbumCompletionSweepResult.IdleAtPendingCeiling);
            }
        }

        var now = DateTime.UtcNow;

        // Discover due canonical albums in SQL using stored normalized keys and existing composite
        // indexes, avoiding full-library song, tracklist, and Spotify-save-date loads on idle passes.
        var dueAlbums = await QueryDueAlbums(db, ownerId, now).ToListAsync(ct);

        if (dueAlbums.Count == 0)
        {
            if (!await OwnerLiveAlbumSongs(db, ownerId).AnyAsync(ct))
                return AlbumCompletionSweepResult.Idle(AlbumCompletionSweepResult.IdleLibraryEmpty);

            var ownerMatchedAlbumSongs = OwnerMatchedAlbumSongs(db, ownerId);
            var hasAnyLinkedCanonical = await db.CanonicalAlbums
                .AsNoTracking()
                .Where(a => a.Status == CanonicalAlbumStatus.Fetched
                    && ownerMatchedAlbumSongs.Any(s =>
                        s.NormalizedArtistKey == a.ArtistKey && s.NormalizedAlbumKey == a.AlbumKey))
                .AnyAsync(ct);

            // Worth telling apart from "nothing due": on a young library CanonicalAlbumFetchService simply
            // hasn't caught up yet, and the honest answer is "ask again shortly", not "nothing to do".
            return AlbumCompletionSweepResult.Idle(hasAnyLinkedCanonical
                ? AlbumCompletionSweepResult.IdleNoCandidates
                : AlbumCompletionSweepResult.IdleNoCanonicalAlbums);
        }

        // Load owned SongRow records only for due (NormalizedArtistKey, NormalizedAlbumKey) pairs,
        // including unmatched live non-duplicate files in those groups so owned-track matching and
        // group counts remain exact.
        var dueByKey = dueAlbums.ToDictionary(a => (a.ArtistKey, a.AlbumKey));
        var artistKeys = dueAlbums.Select(a => a.ArtistKey).Distinct(StringComparer.Ordinal).ToList();
        var albumKeys = dueAlbums.Select(a => a.AlbumKey).Distinct(StringComparer.Ordinal).ToList();

        var candidateSongs = await OwnerLiveAlbumSongs(db, ownerId)
            .Where(s => s.NormalizedArtistKey != null && s.NormalizedAlbumKey != null
                && artistKeys.Contains(s.NormalizedArtistKey)
                && albumKeys.Contains(s.NormalizedAlbumKey))
            .Select(s => new SongRow(
                s.Id, s.NormalizedArtistKey!, s.NormalizedAlbumKey!,
                s.AlbumArtist, s.Artist, s.Album, s.MusicBrainzId, s.DiscNumber, s.TrackNumber,
                s.Title, s.IsCompilation, s.ReleaseTypes, s.EnrichmentStatus,
                s.SourcePath, s.SpotifyId, s.AcquisitionIntent, s.LikedAtUtc))
            .ToListAsync(ct);

        var songsByDueKey = new Dictionary<(string ArtistKey, string AlbumKey), List<SongRow>>(dueByKey.Count);
        var dueSongs = new List<SongRow>(candidateSongs.Count);
        foreach (var song in candidateSongs)
        {
            var key = (song.NormalizedArtistKey, song.NormalizedAlbumKey);
            if (!dueByKey.ContainsKey(key))
                continue;

            if (!songsByDueKey.TryGetValue(key, out var list))
            {
                list = [];
                songsByDueKey[key] = list;
            }

            list.Add(song);
            dueSongs.Add(song);
        }

        if (dueSongs.Count == 0)
            return AlbumCompletionSweepResult.Idle(AlbumCompletionSweepResult.IdleNoCandidates);

        var seeds = await LoadFillSeedsAsync(ownerId, dueSongs, opts, ct);

        var selected = dueAlbums
            .Select(due => (Due: due, Songs: songsByDueKey.GetValueOrDefault((due.ArtistKey, due.AlbumKey))))
            .Where(x => x.Songs is { Count: > 0 }
                && x.Songs.Any(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
                && x.Songs.Any(s => seeds.Contains(s.Id)))
            // Closest to complete first, so a multi-day drain finishes albums instead of scattering.
            .OrderByDescending(x => x.Songs!.Count)
            .ThenBy(x => x.Due.Id)
            .Take(Math.Clamp(opts.AlbumCompletionAlbumsPerSweep, 1, 100))
            .ToList();

        if (selected.Count == 0)
            return AlbumCompletionSweepResult.Idle(AlbumCompletionSweepResult.IdleNoCandidates);

        var selectedIds = selected.Select(x => x.Due.Id).ToList();

        // Hydrate full tracklists untracked and completion states tracked only for the bounded batch.
        var canonicalById = await db.CanonicalAlbums
            .AsNoTracking()
            .Include(a => a.Tracks)
            .Where(a => selectedIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        var markerByAlbumId = await db.AlbumCompletionStates
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && selectedIds.Contains(s.CanonicalAlbumId))
            .ToDictionaryAsync(m => m.CanonicalAlbumId, ct);

        var examined = 0;
        var enqueued = 0;
        var filled = 0;
        var skipped = 0;
        var alreadyComplete = 0;
        // (OwnerUserId, SpotifyTrackId) is uniquely indexed, and rows added for earlier albums in this
        // pass are not visible to a query until the single SaveChanges below — so claims are tracked
        // across the whole sweep, not per album.
        var claimedSpotifyIds = new HashSet<string>(StringComparer.Ordinal);
        var claimedTracks = await LoadInFlightTrackClaimsAsync(ownerId, ct);
        foreach (var (due, ownedSongs) in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (!canonicalById.TryGetValue(due.Id, out var canonical))
                continue;

            examined++;
            var (queued, status) = await ProcessAlbumAsync(
                ownerId, ownedSongs!, canonical,
                markerByAlbumId.GetValueOrDefault(canonical.Id), opts, now, claimedSpotifyIds,
                claimedTracks, ct);

            enqueued += queued;
            switch (status)
            {
                case AlbumCompletionStatus.Filled: filled++; break;
                case AlbumCompletionStatus.Skipped: skipped++; break;
                default: alreadyComplete++; break;
            }
        }

        await db.SaveChangesAsync(ct);

        if (enqueued > 0)
        {
            // Deliberately no jobManager.TryStartJob(JobType.Download): TryStartJob clears the pause
            // flag because it models a user action, and a background drip has no business resurrecting
            // a step the owner paused. DownloadBackgroundService picks Pending items up on its own tick.
            logger.LogInformation(
                "Album completion queued {Count} missing track(s) across {Albums} album(s)",
                enqueued, examined);
        }

        return new AlbumCompletionSweepResult(
            AlbumsExamined: examined,
            TracksQueued: enqueued,
            AlbumsFilled: filled,
            AlbumsSkipped: skipped,
            AlbumsAlreadyComplete: alreadyComplete);
    }

    private static IQueryable<SongMetadata> OwnerLiveAlbumSongs(MusicHoarderDbContext db, Guid ownerId) =>
        db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId)
            .ExcludingDemoTenant()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && s.Album != null && s.Album != "");

    private static IQueryable<SongMetadata> OwnerMatchedAlbumSongs(MusicHoarderDbContext db, Guid ownerId) =>
        OwnerLiveAlbumSongs(db, ownerId)
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched
                && s.NormalizedArtistKey != null && s.NormalizedArtistKey != ""
                && s.NormalizedAlbumKey != null && s.NormalizedAlbumKey != "");

    /// <summary>
    /// Fetched canonical albums that have a matching live matched song for <paramref name="ownerId"/>
    /// and are due for a sweep: never swept, re-fetched since the last look (a later edition may have
    /// added tracks), or past their revisit timer. A skipped album has a null timer and so only ever
    /// returns via a re-fetch — a compilation does not stop being one.
    /// </summary>
    internal static IQueryable<DueAlbumKey> QueryDueAlbums(
        MusicHoarderDbContext db, Guid ownerId, DateTime now)
    {
        var ownerMatchedAlbumSongs = OwnerMatchedAlbumSongs(db, ownerId);
        var ownerStates = db.AlbumCompletionStates
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.OwnerUserId == ownerId);

        return db.CanonicalAlbums
            .AsNoTracking()
            .Where(a => a.Status == CanonicalAlbumStatus.Fetched
                && ownerMatchedAlbumSongs.Any(s =>
                    s.NormalizedArtistKey == a.ArtistKey && s.NormalizedAlbumKey == a.AlbumKey)
                // Negated "already swept and not due" — since (OwnerUserId, CanonicalAlbumId) is unique,
                // this is true iff no state exists OR FetchedAtUtc > LastSweptAtUtc OR NextSweepAfterUtc <= now.
                && !ownerStates.Any(m => m.CanonicalAlbumId == a.Id
                    && (a.FetchedAtUtc == null || a.FetchedAtUtc <= m.LastSweptAtUtc)
                    && (m.NextSweepAfterUtc == null || m.NextSweepAfterUtc > now)))
            .Select(a => new DueAlbumKey(a.Id, a.ArtistKey, a.AlbumKey));
    }

    /// <summary>
    /// The owned songs that may start a fill (<see cref="AlbumCompletionEligibility.StartsFill"/>), read
    /// through the same provenance the album page shows, so "why is this here" and "why was its album
    /// filled" cannot disagree.
    /// </summary>
    private async Task<HashSet<int>> LoadFillSeedsAsync(
        Guid ownerId, IReadOnlyList<SongRow> songs, MusicEnricherOptions opts, CancellationToken ct)
    {
        var saveDates = await SpotifySaveDates.LoadForOwnerSongsAsync(
            db, ownerId, songs.Select(s => s.Id), songs.Select(s => s.SpotifyId), ct);
        var seeds = new HashSet<int>();
        foreach (var song in songs)
        {
            var origin = SongOriginResolver.Resolve(
                song.SourcePath, saveDates.LinkFor(song.Id), opts.DownloadDirectory,
                syncOptions.Value.SyncedSourceDirectory);
            var reason = SongProvenanceService.ReasonFor(song.Intent, origin);
            var liked = song.LikedAtUtc is not null
                || saveDates.SaveDateFor(song.Id, song.SpotifyId, linkAdded: null) is not null;
            if (AlbumCompletionEligibility.StartsFill(reason, liked))
                seeds.Add(song.Id);
        }

        return seeds;
    }

    /// <summary>
    /// The (artist, title) of every album-fill track this owner already has an acquisition in flight
    /// for — queued, downloading, downloaded, or found already owned. Everything except the two
    /// terminal failures, which stay per-album tombstones so a sibling edition may still try.
    /// <para>
    /// The per-album tombstone in <see cref="ProcessAlbumAsync"/> cannot see this: a recording belongs
    /// to as many <see cref="CanonicalAlbum"/> rows as it has editions ("DAMN." and "DAMN. COLLECTORS
    /// EDITION" reconcile to two rows under two album keys), and each of those albums tombstones only
    /// its own items. Without a claim spanning albums the shared tracks are queued once per edition and
    /// the downloader fetches the same recording twice, minutes apart, into two files.
    /// </para>
    /// </summary>
    private async Task<HashSet<(string Artist, string Title)>> LoadInFlightTrackClaimsAsync(
        Guid ownerId, CancellationToken ct)
    {
        var rows = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.OwnerUserId == ownerId
                && w.Origin == WishlistItemOrigin.AlbumCompletion
                && w.Status != WishlistItemStatus.NotFound
                // A Failed row with a scheduled retry is still in flight, not a tombstone.
                && (w.Status != WishlistItemStatus.Failed || w.NextAttemptAtUtc != null))
            .Select(w => new { w.Artist, w.Title })
            .ToListAsync(ct);

        var claims = new HashSet<(string, string)>(rows.Count);
        foreach (var row in rows)
        {
            if (TrackClaimKey(row.Artist, row.Title) is { } key)
                claims.Add(key);
        }

        return claims;
    }

    /// <summary>
    /// Identity of one acquisition across albums. Normalized on both halves so the two editions' takes
    /// on the same recording collide — which is the entire point — and null when either half is blank,
    /// since an empty key would fold every untitled track into one claim.
    /// </summary>
    private static (string Artist, string Title)? TrackClaimKey(string? artist, string? title)
    {
        var artistKey = TitleNormalizer.NormalizeForSearch(artist);
        var titleKey = TitleNormalizer.NormalizeForSearch(title);
        return artistKey.Length == 0 || titleKey.Length == 0 ? null : (artistKey, titleKey);
    }

    private async Task<(int Queued, AlbumCompletionStatus Status)> ProcessAlbumAsync(
        Guid ownerId,
        IReadOnlyList<SongRow> owned,
        CanonicalAlbum canonical,
        AlbumCompletionState? marker,
        MusicEnricherOptions opts,
        DateTime now,
        HashSet<string> claimedSpotifyIds,
        HashSet<(string Artist, string Title)> claimedTracks,
        CancellationToken ct)
    {
        var candidateFacts = owned
            .Select(s => new AlbumCompletionCandidate(s.AlbumArtist, s.Artist, s.Album, s.IsCompilation, s.ReleaseTypes))
            .ToList();

        var skipReason = AlbumCompletionEligibility.Skip(candidateFacts, canonical, opts);
        if (skipReason is not null)
        {
            UpsertMarker(ownerId, canonical, marker, AlbumCompletionStatus.Skipped, owned.Count, 0, skipReason, now);
            return (0, AlbumCompletionStatus.Skipped);
        }

        var orderedTracks = canonical.Tracks
            .OrderBy(t => t.DiscNumber)
            .ThenBy(t => t.TrackNumber)
            .ToList();

        // The same call the album page makes, so "missing" means the same thing in both places.
        var ownedInfos = owned
            .Select(s => new OwnedTrackInfo(s.Id, s.MusicBrainzId, s.DiscNumber, s.TrackNumber, s.Title))
            .ToList();
        var matched = AlbumOwnedTrackMatcher.Match(orderedTracks, ownedInfos, opts.IdentityTitleThreshold);

        // Every item ever created for this album, any status. Failed/NotFound are terminal — nothing
        // resets them — so they act as permanent tombstones and cost nothing to honour.
        var existing = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.CanonicalAlbumId == canonical.Id)
            .Select(w => w.Title)
            .ToListAsync(ct);
        var existingKeys = existing
            .Select(TitleNormalizer.NormalizeForSearch)
            .Where(k => k.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        // A canonical track carries no artist of its own, so every filled track is searched under the
        // album artist. That is correct on a real album and catastrophic on a compilation — which is
        // exactly what AlbumCompletionEligibility refuses to let through.
        var artist = !string.IsNullOrWhiteSpace(canonical.DisplayArtist)
            ? canonical.DisplayArtist!
            : owned.Select(s => s.AlbumArtist ?? s.Artist).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) ?? string.Empty;
        var album = !string.IsNullOrWhiteSpace(canonical.DisplayTitle)
            ? canonical.DisplayTitle
            : owned.Select(s => s.Album).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));

        var missing = new List<CanonicalAlbumTrack>();
        foreach (var track in orderedTracks)
        {
            if (matched.ContainsKey(track.Id)) continue;
            if (string.IsNullOrWhiteSpace(track.Title)) continue;
            // Not every provider in the winning cluster backs a contested track, so it's usually a
            // deluxe/bonus phantom that no downloader will find — pure NotFound noise.
            if (opts.AlbumCompletionSkipContestedTracks && track.IsContested) continue;

            var key = TitleNormalizer.NormalizeForSearch(track.Title);
            if (key.Length > 0 && existingKeys.Contains(key)) continue;

            // The same recording under a second edition's album key. `existingKeys` is scoped to this
            // canonical album and cannot see the sibling's rows, so this is the only thing standing
            // between an overlapping edition and a second download of a track already on its way.
            if (TrackClaimKey(artist, track.Title) is { } claimed && claimedTracks.Contains(claimed))
                continue;

            missing.Add(track);
        }

        if (missing.Count == 0)
        {
            UpsertMarker(ownerId, canonical, marker, AlbumCompletionStatus.NothingMissing, owned.Count, 0, null, now);
            return (0, AlbumCompletionStatus.NothingMissing);
        }

        var take = Math.Clamp(opts.AlbumCompletionMaxTracksPerAlbum, 1, 500);
        if (missing.Count > take)
        {
            logger.LogInformation(
                "Album completion capped {Album} at {Take} of {Total} missing track(s) (AlbumCompletionMaxTracksPerAlbum)",
                canonical.DisplayTitle, take, missing.Count);
            missing = missing.Take(take).ToList();
        }

        // The identity the download chain needs. Resolved here, once per album, rather than at download
        // time: the canonical tracklist and its Spotify counterpart are album-shaped, so one lookup
        // identifies every missing track — and a queued item that already carries the id survives a
        // later retry without asking Spotify again.
        var spotifyIds = await ResolveSpotifyIdsAsync(ownerId, canonical, missing, claimedSpotifyIds, ct);

        foreach (var track in missing)
        {
            // Claimed as the row is created, not after SaveChanges: the rest of this pass reads the set
            // rather than the database, which has not seen any of these rows yet.
            if (TrackClaimKey(artist, track.Title) is { } claim)
                claimedTracks.Add(claim);

            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = ownerId,
                // No WishlistSource: that models a remote collection with a sync loop, which this isn't.
                WishlistSourceId = null,
                Origin = WishlistItemOrigin.AlbumCompletion,
                CanonicalAlbumId = canonical.Id,
                Title = Truncate(track.Title!, 512),
                Artist = Truncate(artist, 512),
                Album = album is null ? null : Truncate(album, 512),
                DurationMs = track.DurationMs ?? 0,
                AlbumArt = canonical.CoverArtUrl is null ? null : Truncate(canonical.CoverArtUrl, 1024),
                // Not "the owner saved this on Spotify" — it is the acquisition key the lossless
                // provider resolves to a source. Null when unresolvable; the chain then falls through.
                SpotifyTrackId = spotifyIds.GetValueOrDefault(track.Id),
                // Means "when the owner saved it on Spotify", and they never did. Left null rather than
                // faked; the Origin discriminator is what orders the download queue.
                SpotifyAddedAtUtc = null,
                Status = WishlistItemStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            });
        }

        UpsertMarker(ownerId, canonical, marker, AlbumCompletionStatus.Filled, owned.Count, missing.Count, null, now);
        return (missing.Count, AlbumCompletionStatus.Filled);
    }

    /// <summary>
    /// Spotify track ids for the tracks about to be queued, minus any id already spoken for. One
    /// wishlist row per (owner, Spotify track) is a unique index, and a fill track can legitimately
    /// resolve to a track the owner already wishlisted from Spotify — that row is the better claimant,
    /// so this one is simply left unidentified rather than colliding.
    /// </summary>
    private async Task<Dictionary<int, string>> ResolveSpotifyIdsAsync(
        Guid ownerId,
        CanonicalAlbum canonical,
        IReadOnlyList<CanonicalAlbumTrack> missing,
        HashSet<string> claimedSpotifyIds,
        CancellationToken ct)
    {
        var resolved = await identityResolver.ResolveSpotifyTrackIdsAsync(canonical, missing, ct);
        if (resolved.Count == 0)
            return [];

        var ids = resolved.Values.Distinct(StringComparer.Ordinal).ToList();
        var taken = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId && w.SpotifyTrackId != null && ids.Contains(w.SpotifyTrackId))
            .Select(w => w.SpotifyTrackId!)
            .ToListAsync(ct);
        claimedSpotifyIds.UnionWith(taken);

        var usable = new Dictionary<int, string>(resolved.Count);
        foreach (var (trackId, spotifyId) in resolved)
        {
            if (claimedSpotifyIds.Add(spotifyId))
                usable[trackId] = spotifyId;
        }

        return usable;
    }

    private void UpsertMarker(
        Guid ownerId,
        CanonicalAlbum canonical,
        AlbumCompletionState? marker,
        AlbumCompletionStatus status,
        int ownedCount,
        int enqueuedCount,
        string? skipReason,
        DateTime now)
    {
        if (marker is null)
        {
            marker = new AlbumCompletionState
            {
                OwnerUserId = ownerId,
                CanonicalAlbumId = canonical.Id,
                CreatedAtUtc = now,
            };
            db.AlbumCompletionStates.Add(marker);
        }

        marker.Status = status;
        marker.LastSweptAtUtc = now;
        // A skip has no timer: it's a property of the release, not of the moment. Only a re-fetched
        // canonical album can bring it back.
        marker.NextSweepAfterUtc = status == AlbumCompletionStatus.Skipped
            ? null
            : now.AddDays(Math.Clamp(options.Value.AlbumCompletionRevisitDays, 0, 3650));
        marker.OwnedTrackCount = ownedCount;
        marker.CanonicalTrackCount = canonical.Tracks.Count;
        marker.EnqueuedTrackCount = enqueuedCount;
        marker.SkipReason = skipReason;
        marker.UpdatedAtUtc = now;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
