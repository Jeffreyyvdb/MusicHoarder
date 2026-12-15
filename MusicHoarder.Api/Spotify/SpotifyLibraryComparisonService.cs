using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Spotify;

public partial class SpotifyLibraryComparisonService(
    ISpotifyApiService spotifyApi,
    IServiceScopeFactory scopeFactory,
    IOwnerLookupService ownerLookup,
    INavidromeLikeEnqueuer navidromeLikeEnqueuer,
    ITrackSyncEnqueuer trackSyncEnqueuer,
    IOptions<SpotifyOptions> spotifyOptions,
    ILogger<SpotifyLibraryComparisonService> logger) : ISpotifyLibraryComparisonService
{
    public const string SourceLikedSync = "liked_sync";
    public const string SourceApiPage = "api_page";
    public const string SourcePlaylistExport = "playlist_export";

    public Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
        IReadOnlyList<SpotifyTrackItem> tracks,
        string source,
        CancellationToken ct = default) =>
        UpsertMatchesForTracksAsync(tracks, source, preloadedIndex: null, ct);

    public async Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
        IReadOnlyList<SpotifyTrackItem> tracks,
        string source,
        TrackIndex? preloadedIndex,
        CancellationToken ct = default)
    {
        if (tracks.Count == 0)
            return new Dictionary<string, SpotifyLibraryMatchInfo>(StringComparer.OrdinalIgnoreCase);

        var index = preloadedIndex ?? await LoadTrackIndexCoreAsync(ct);
        var now = DateTime.UtcNow;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var ids = tracks
            .Select(t => t.SpotifyId)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ownerId = ownerLookup.OwnerUserId;
        var existingRows = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId && ids.Contains(m.SpotifyTrackId))
            .ToListAsync(ct);
        var existingById = existingRows.ToDictionary(r => r.SpotifyTrackId, StringComparer.OrdinalIgnoreCase);

        var dict = new Dictionary<string, SpotifyLibraryMatchInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var song in tracks.DistinctBy(t => t.SpotifyId, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(song.SpotifyId))
                continue;

            var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(song, index);
            var row = ToPersistedRow(song, status, matched, confidence, source, now);
            if (existingById.TryGetValue(song.SpotifyId, out var existing))
            {
                // Only the liked sweep says whether a track is liked. This refreshes the match and
                // leaves the row's source and save date as they are: a playlist's add date is not a
                // save date, and unchanged columns stay out of the UPDATE, so a sweep that marks the
                // row liked meanwhile is not undone.
                row.Source = existing.Source;
                row.SpotifyAddedAtUtc = existing.SpotifyAddedAtUtc;
                CopyMatchOntoExisting(existing, row);
            }
            else
            {
                db.SpotifyTrackLibraryMatches.Add(row);
                existingById[song.SpotifyId] = row;
            }

            dict[song.SpotifyId] = ToApiInfo(status, matched, confidence);
        }

        await db.SaveChangesAsync(ct);
        return dict;
    }

    public async Task<IReadOnlyList<SpotifyTrackItem>> AttachLibraryMatchesAsync(
        IReadOnlyList<SpotifyTrackItem> tracks,
        CancellationToken ct = default)
    {
        if (tracks.Count == 0)
            return tracks;

        var ids = tracks
            .Select(t => t.SpotifyId)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var ownerId = ownerLookup.OwnerUserId;
        var cached = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.OwnerUserId == ownerId && ids.Contains(m.SpotifyTrackId))
            .ToListAsync(ct);

        var byId = cached.ToDictionary(c => c.SpotifyTrackId, StringComparer.OrdinalIgnoreCase);
        var missingTracks = tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.SpotifyId) && !byId.ContainsKey(t.SpotifyId))
            .DistinctBy(t => t.SpotifyId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>? computed = null;
        if (missingTracks.Count > 0)
            computed = await UpsertMatchesForTracksAsync(missingTracks, SourceApiPage, ct);

        // Which of these tracks the owner has already wishlisted — independent of library match
        // (a NotInLibrary track can still be on the wishlist), so the overview can flag both states.
        var wishlisted = await LoadWishlistedIdsAsync(db, ids, ct);

        return tracks.Select(t =>
        {
            if (string.IsNullOrWhiteSpace(t.SpotifyId))
                return t;
            var inWishlist = wishlisted.Contains(t.SpotifyId);
            if (byId.TryGetValue(t.SpotifyId, out var row))
                return t with { LibraryMatch = RowToMatchInfo(row), IsInWishlist = inWishlist };
            if (computed?.TryGetValue(t.SpotifyId, out var info) == true)
                return t with { LibraryMatch = info, IsInWishlist = inWishlist };
            return t with { IsInWishlist = inWishlist };
        }).ToList();
    }

    /// <summary>
    /// Returns the subset of <paramref name="spotifyIds"/> that are on the owner's wishlist (any source/status).
    /// </summary>
    private async Task<HashSet<string>> LoadWishlistedIdsAsync(
        MusicHoarderDbContext db, IReadOnlyList<string> spotifyIds, CancellationToken ct)
    {
        if (spotifyIds.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);

        var ownerId = ownerLookup.OwnerUserId;
        var ids = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.OwnerUserId == ownerId && w.SpotifyTrackId != null && spotifyIds.Contains(w.SpotifyTrackId))
            .Select(w => w.SpotifyTrackId!)
            .ToListAsync(ct);
        return new HashSet<string>(ids, StringComparer.Ordinal);
    }

    private static SpotifyLibraryMatchInfo RowToMatchInfo(SpotifyTrackLibraryMatch row) =>
        new(
            ((ComparisonMatchStatus)row.MatchStatus).ToString(),
            row.MatchedSongId,
            row.MatchConfidence,
            row.MatchedTitle,
            row.MatchedArtist,
            row.MatchedEnrichmentStatus);

    public async Task SyncLikedSongsMatchesAsync(CancellationToken ct = default)
    {
        var index = await LoadTrackIndexCoreAsync(ct);
        var now = DateTime.UtcNow;
        int total = 0, inLibrary = 0, possible = 0, notIn = 0, autoLiked = 0;
        const int batchSize = 50;
        var spotifyOffset = 0;
        var autoLikeEnabled = spotifyOptions.Value.AutoLikeMatchedSongs;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        // The account the pages come from, read before any page is written: a lookup that fails then ends
        // the sweep before it changed anything, not halfway through.
        var accountId = autoLikeEnabled ? (await spotifyApi.BindLibraryAsync(ct)).AccountId : null;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        while (true)
        {
            var pageReadAtUtc = DateTime.UtcNow;
            var page = await spotifyApi.GetLikedSongsAsync(spotifyOffset, batchSize, ct);
            total = page.Total;

            var pageIds = page.Items
                .Select(s => s.SpotifyId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var ownerId = ownerLookup.OwnerUserId;
            var existingRows = await db.SpotifyTrackLibraryMatches
                .IgnoreQueryFilters()
                .Where(m => m.OwnerUserId == ownerId && pageIds.Contains(m.SpotifyTrackId))
                .ToListAsync(ct);
            var existingById = existingRows.ToDictionary(r => r.SpotifyTrackId, StringComparer.OrdinalIgnoreCase);

            // Song ids to auto-like from this page: only exact ("InLibrary") matches, never fuzzy
            // "possible" matches, so an uncertain match can't like the wrong track.
            var pageAutoLikes = new List<(int SongId, string TrackId)>();

            foreach (var song in page.Items)
            {
                if (string.IsNullOrWhiteSpace(song.SpotifyId))
                    continue;
                seenIds.Add(song.SpotifyId);

                var (status, matched, confidence) = SpotifyTrackLibraryMatcher.FindBestMatch(song, index);
                switch (status)
                {
                    case ComparisonMatchStatus.InLibrary: inLibrary++; break;
                    case ComparisonMatchStatus.PossibleMatch: possible++; break;
                    case ComparisonMatchStatus.NotInLibrary: notIn++; break;
                }

                if (autoLikeEnabled && status == ComparisonMatchStatus.InLibrary && matched is not null)
                    pageAutoLikes.Add((matched.Id, song.SpotifyId));

                var row = ToPersistedRow(song, status, matched, confidence, SourceLikedSync, now);
                if (existingById.TryGetValue(song.SpotifyId, out var existing))
                    CopyMatchOntoExisting(existing, row);
                else
                {
                    db.SpotifyTrackLibraryMatches.Add(row);
                    existingById[song.SpotifyId] = row;
                }
            }

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();

            if (pageAutoLikes.Count > 0 && accountId is not null)
                autoLiked += await AutoLikeMatchedSongsAsync(db, ownerId, accountId, pageAutoLikes, pageReadAtUtc, now, ct);
            db.ChangeTracker.Clear();

            // By position, not by tracks parsed: an unavailable track takes a place in the feed
            // but is left out of the page.
            spotifyOffset += batchSize;
            if (spotifyOffset >= page.Total)
                break;
        }

        var ownerIdSync = ownerLookup.OwnerUserId;
        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerIdSync, ct);
        if (settings is not null)
        {
            settings.SpotifyLikedMatchTotal = total;
            settings.SpotifyLikedMatchInLibrary = inLibrary;
            settings.SpotifyLikedMatchPossible = possible;
            settings.SpotifyLikedMatchNotInLibrary = notIn;
            settings.SpotifyLikedMatchStatsUpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
        }

        var unliked = await ForgetUnlikedTracksAsync(db, seenIds, now, ct);

        logger.LogInformation(
            "Spotify liked library match sync finished: total={Total}, inLibrary={InLib}, possible={Possible}, notInLibrary={NotIn}, autoLiked={AutoLiked}, unliked={Unliked}",
            total, inLibrary, possible, notIn, autoLiked, unliked);
    }

    /// <summary>
    /// Turns the owner's liked-songs rows for tracks the sweep did not see, and that Spotify confirms
    /// are not liked now, into plain match-cache rows. Not being seen is not proof: Spotify pages by
    /// offset, so a like and an unlike during the sweep can move a liked track onto a page already
    /// read, and another sweep may have written the row since this one started. Asking Spotify about
    /// each candidate settles both. The match stays, because the wishlist download and the playlist
    /// views still read it for that track; the row leaves the liked views and stops giving the song
    /// a save date. If Spotify cannot answer, this throws before writing anything.
    /// </summary>
    private async Task<int> ForgetUnlikedTracksAsync(
        MusicHoarderDbContext db, IReadOnlyCollection<string> seenIds, DateTime now, CancellationToken ct)
    {
        var ownerId = ownerLookup.OwnerUserId;
        var candidates = await db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId
                && m.Source == SourceLikedSync
                && !seenIds.Contains(m.SpotifyTrackId))
            .ToListAsync(ct);
        if (candidates.Count == 0)
            return 0;

        var library = await spotifyApi.BindLibraryAsync(ct);
        var unliked = new List<SpotifyTrackLibraryMatch>();
        foreach (var batch in candidates.Chunk(SpotifyApiService.MaxLibraryUris))
        {
            var liked = await library.ContainsAsync(batch.Select(m => m.SpotifyTrackId).ToList(), ct);
            unliked.AddRange(batch.Where((_, i) => !liked[i]));
        }

        foreach (var row in unliked)
        {
            row.Source = SourceApiPage;
            row.SpotifyAddedAtUtc = null;
            row.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
        return unliked.Count;
    }

    /// <summary>
    /// Likes the owner's library songs behind the given ids that aren't already liked, then propagates
    /// each newly-liked song through the standard like plumbing (Navidrome star + Sync push) exactly as
    /// the manual like endpoint does. Additive only: already-liked songs are skipped so a re-sweep never
    /// re-enqueues them, and it never removes a like. Returns the number of songs newly liked.
    /// </summary>
    private async Task<int> AutoLikeMatchedSongsAsync(
        MusicHoarderDbContext db, Guid ownerId, string accountId, IReadOnlyCollection<(int SongId, string TrackId)> matches,
        DateTime pageReadAtUtc, DateTime now, CancellationToken ct)
    {
        // IgnoreQueryFilters + explicit owner: this runs from a background sweep with no HttpContext, so
        // the ambient multi-tenant filter would resolve to Guid.Empty and match nothing (see TrackIndex.LoadAsync).
        // A song unliked here stays in Liked Songs until the like mirror has sent the unlike. Liking it
        // again from that list would undo the unlike before it ever reached Spotify. A write still
        // pending may be a save that landed, which the mirror has yet to learn and undo. And a row that
        // changed after the page was read may be a removal the page predates.
        var unlikeNotSent = db.SpotifyLikeMirrors
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId
                && (m.LastSyncedLiked == true || m.PendingLiked != null || m.UpdatedAtUtc >= pageReadAtUtc))
            .Select(m => m.SongId);

        // The like mirror keeps an unliked song's track saved while a copy of its recording is liked. That
        // track matching another copy is the unlike still waiting, not a new like, and liking that copy would
        // keep the track saved after the last liked copy goes. A row about another account holds nothing in
        // the one this page came from.
        var pageTrackIds = matches.Select(m => m.TrackId).Distinct(StringComparer.Ordinal).ToList();
        var unlikeWaiting = (await db.SpotifyLikeMirrors
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId && m.SpotifyAccountId == accountId
                && m.SpotifyTrackId != null && pageTrackIds.Contains(m.SpotifyTrackId)
                && (m.PendingLiked != null || m.UpdatedAtUtc >= pageReadAtUtc
                    || (m.LastSyncedLiked == true && m.Song!.LikedAtUtc == null)))
            .Select(m => m.SpotifyTrackId!)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var songIds = matches.Where(m => !unlikeWaiting.Contains(m.TrackId)).Select(m => m.SongId).Distinct().ToList();

        var toLike = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId
                && s.DeletedAtUtc == null
                && s.LikedAtUtc == null
                && songIds.Contains(s.Id)
                && !unlikeNotSent.Contains(s.Id))
            .ToListAsync(ct);

        if (toLike.Count == 0)
            return 0;

        // Pages are read with whatever token is stored then, so a reconnect to another account during the
        // sweep would weigh this page against the wrong account's rows. Asked after the page was read, the
        // account is the page's own when it still matches the one the sweep began with.
        if ((await spotifyApi.BindLibraryAsync(ct)).AccountId != accountId)
            return 0;

        foreach (var song in toLike)
            song.LikedAtUtc = now;

        await db.SaveChangesAsync(ct);

        // Propagate after the like commits. Both enqueuers are inert unless their feature is configured
        // (Navidrome credentials / Sync push mode) and both skip the demo tenant internally.
        foreach (var song in toLike)
        {
            navidromeLikeEnqueuer.TryEnqueue(song.Id, song.OwnerUserId);
            trackSyncEnqueuer.TryEnqueue(song.Id, song.OwnerUserId);
        }

        logger.LogInformation("Auto-liked {Count} library songs matched from Spotify liked songs", toLike.Count);
        return toLike.Count;
    }

    public async Task<SpotifyComparisonResponse> CompareAsync(
        int offset = 0,
        int limit = 50,
        ComparisonMatchStatus? matchStatus = null,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        offset = Math.Max(0, offset);

        if (matchStatus is null)
        {
            var likedSongs = await spotifyApi.GetLikedSongsAsync(offset, limit, ct);
            var withMatch = await AttachLibraryMatchesAsync(likedSongs.Items, ct);
            var items = withMatch.Select(ToComparisonItemFromTrack).ToList();
            return new SpotifyComparisonResponse(likedSongs.Total, likedSongs.Offset, likedSongs.Limit, items);
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var statusInt = (int)matchStatus.Value;
        var ownerIdCmp = ownerLookup.OwnerUserId;
        var baseQuery = db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.OwnerUserId == ownerIdCmp
                && m.Source == SourceLikedSync
                && m.MatchStatus == statusInt);

        var totalFiltered = await baseQuery.CountAsync(ct);
        var rows = await baseQuery
            .OrderByDescending(m => m.SpotifyAddedAtUtc ?? m.UpdatedAtUtc)
            .ThenBy(m => m.SpotifyTrackId)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);

        var wishlisted = await LoadWishlistedIdsAsync(db, rows.Select(r => r.SpotifyTrackId).ToList(), ct);
        var itemsFromDb = rows.Select(r => ToComparisonItemFromRow(r, wishlisted.Contains(r.SpotifyTrackId))).ToList();
        return new SpotifyComparisonResponse(totalFiltered, offset, limit, itemsFromDb);
    }

    public async Task<SpotifyComparisonSummaryResponse> GetSummaryAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var ownerId = ownerLookup.OwnerUserId;
        var settings = await db.SpotifySettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);

        if (settings?.SpotifyLikedMatchTotal is int t &&
            settings.SpotifyLikedMatchInLibrary is int il &&
            settings.SpotifyLikedMatchPossible is int pm &&
            settings.SpotifyLikedMatchNotInLibrary is int ni)
        {
            return new SpotifyComparisonSummaryResponse(t, il, pm, ni);
        }

        // No background sync yet — avoid scanning Spotify on summary; return zeros until sync runs.
        return new SpotifyComparisonSummaryResponse(0, 0, 0, 0);
    }

    private static SpotifyComparisonItem ToComparisonItemFromTrack(SpotifyTrackItem t)
    {
        var info = t.LibraryMatch;
        var status = ParseStatus(info?.MatchStatus) ?? ComparisonMatchStatus.NotInLibrary;
        ComparisonMatchedTrack? mt = null;
        double? conf = info?.MatchConfidence;
        if (info?.MatchedSongId is int id && id > 0)
        {
            mt = new ComparisonMatchedTrack(
                id,
                info.MatchedTitle,
                info.MatchedArtist,
                info.MatchedEnrichmentStatus ?? "");
        }

        return new SpotifyComparisonItem(
            t.SpotifyId,
            t.Title,
            t.Artist,
            t.Album,
            t.AlbumArt,
            t.DurationMs,
            t.AddedAt,
            status,
            mt,
            conf,
            t.IsInWishlist);
    }

    private static SpotifyComparisonItem ToComparisonItemFromRow(SpotifyTrackLibraryMatch m, bool isInWishlist)
    {
        var status = (ComparisonMatchStatus)m.MatchStatus;
        ComparisonMatchedTrack? mt = null;
        if (m.MatchedSongId is int id && id > 0)
        {
            mt = new ComparisonMatchedTrack(
                id,
                m.MatchedTitle,
                m.MatchedArtist,
                m.MatchedEnrichmentStatus ?? "");
        }

        return new SpotifyComparisonItem(
            m.SpotifyTrackId,
            m.SpotifyTitle ?? "",
            m.SpotifyArtist ?? "",
            m.SpotifyAlbum ?? "",
            null,
            m.SpotifyDurationMs ?? 0,
            m.SpotifyAddedAtUtc ?? m.UpdatedAtUtc,
            status,
            mt,
            m.MatchConfidence,
            isInWishlist);
    }

    private static ComparisonMatchStatus? ParseStatus(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        return Enum.TryParse<ComparisonMatchStatus>(s, ignoreCase: true, out var v) ? v : null;
    }

    private static SpotifyLibraryMatchInfo ToApiInfo(
        ComparisonMatchStatus status,
        ComparisonMatchedTrack? matched,
        double? confidence)
    {
        var mt = matched;
        return new SpotifyLibraryMatchInfo(
            status.ToString(),
            mt?.Id,
            confidence,
            mt?.Title,
            mt?.Artist,
            mt?.EnrichmentStatus);
    }

    private SpotifyTrackLibraryMatch ToPersistedRow(
        SpotifyTrackItem song,
        ComparisonMatchStatus status,
        ComparisonMatchedTrack? matched,
        double? confidence,
        string source,
        DateTime now)
    {
        return new SpotifyTrackLibraryMatch
        {
            OwnerUserId = ownerLookup.OwnerUserId,
            SpotifyTrackId = song.SpotifyId,
            MatchStatus = (int)status,
            MatchedSongId = matched?.Id,
            MatchConfidence = confidence,
            MatchedTitle = matched?.Title,
            MatchedArtist = matched?.Artist,
            MatchedEnrichmentStatus = matched?.EnrichmentStatus,
            UpdatedAtUtc = now,
            Source = source,
            SpotifyTitle = song.Title,
            SpotifyArtist = song.Artist,
            SpotifyAlbum = song.Album,
            SpotifyDurationMs = song.DurationMs,
            SpotifyAddedAtUtc = song.AddedAt == DateTime.MinValue ? null : song.AddedAt,
        };
    }

    private static void CopyMatchOntoExisting(SpotifyTrackLibraryMatch target, SpotifyTrackLibraryMatch from)
    {
        target.MatchStatus = from.MatchStatus;
        target.MatchedSongId = from.MatchedSongId;
        target.MatchConfidence = from.MatchConfidence;
        target.MatchedTitle = from.MatchedTitle;
        target.MatchedArtist = from.MatchedArtist;
        target.MatchedEnrichmentStatus = from.MatchedEnrichmentStatus;
        target.UpdatedAtUtc = from.UpdatedAtUtc;
        target.Source = from.Source;
        target.SpotifyTitle = from.SpotifyTitle;
        target.SpotifyArtist = from.SpotifyArtist;
        target.SpotifyAlbum = from.SpotifyAlbum;
        target.SpotifyDurationMs = from.SpotifyDurationMs;
        target.SpotifyAddedAtUtc = from.SpotifyAddedAtUtc;
    }

    public async Task<TrackIndex?> LoadTrackIndexAsync(CancellationToken ct = default) =>
        await LoadTrackIndexCoreAsync(ct);

    private async Task<TrackIndex> LoadTrackIndexCoreAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var index = await TrackIndex.LoadAsync(db, ownerLookup.OwnerUserId, ct);
        logger.LogDebug("Loaded {Count} library tracks for comparison", index.Entries.Count);
        return index;
    }
}
