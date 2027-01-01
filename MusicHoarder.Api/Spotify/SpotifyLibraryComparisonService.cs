using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Spotify;

public partial class SpotifyLibraryComparisonService(
    ISpotifyApiService spotifyApi,
    IServiceScopeFactory scopeFactory,
    IOwnerLookupService ownerLookup,
    INavidromeLikeEnqueuer navidromeLikeEnqueuer,
    ITrackSyncEnqueuer trackSyncEnqueuer,
    IProviderRegistry providerRegistry,
    SpotifyLikeSweepGate likeSweepGate,
    ILogger<SpotifyLibraryComparisonService> logger) : ISpotifyLibraryComparisonService
{
    public const string SourceLikedSync = "liked_sync";
    public const string SourceApiPage = "api_page";
    public const string SourcePlaylistExport = "playlist_export";

    public async Task<IReadOnlyDictionary<string, SpotifyLibraryMatchInfo>> UpsertMatchesForTracksAsync(
        IReadOnlyList<SpotifyTrackItem> tracks,
        string source,
        TrackIndex? preloadedIndex,
        CancellationToken ct = default)
    {
        if (tracks.Count == 0)
            return new Dictionary<string, SpotifyLibraryMatchInfo>(StringComparer.OrdinalIgnoreCase);

        var index = preloadedIndex ?? await LoadTrackIndexAsync(ct);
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
            computed = await UpsertMatchesForTracksAsync(missingTracks, SourceApiPage, preloadedIndex: null, ct);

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
        var index = await LoadTrackIndexAsync(ct);
        var now = DateTime.UtcNow;
        int total = 0, inLibrary = 0, possible = 0, notIn = 0, autoLiked = 0;
        const int batchSize = 50;
        var spotifyOffset = 0;
        var autoLikeEnabled = await providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationSpotifyAutoLike, ct);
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
        await SettleUnlikedOnBothSidesAsync(db, ownerId, library.AccountId, unliked, ct);
        return unliked.Count;
    }

    /// <summary>
    /// A song unliked here whose track has now left Liked Songs too is unliked on both sides, so liking the
    /// track on Spotify again is a new like. The like mirror records this when it removes the track itself,
    /// but it may be off and the owner may have unliked the track on Spotify.
    /// </summary>
    private async Task SettleUnlikedOnBothSidesAsync(
        MusicHoarderDbContext db, Guid ownerId, string accountId,
        IReadOnlyCollection<SpotifyTrackLibraryMatch> unliked, CancellationToken ct)
    {
        if (unliked.Count == 0)
            return;

        using var turn = await likeSweepGate.EnterAsync(ct);
        var trackIds = unliked.Select(m => m.SpotifyTrackId).ToList();
        var rows = await db.SpotifyLikeMirrors
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId && m.SpotifyAccountId == accountId
                && m.LastSyncedLiked == true && m.PendingLiked == null
                && m.SpotifyTrackId != null && trackIds.Contains(m.SpotifyTrackId)
                && m.Song!.LikedAtUtc == null)
            .ToListAsync(ct);
        foreach (var row in rows)
            row.Settle(liked: false, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Likes the owner's library songs behind the given ids that aren't already liked, then propagates
    /// each newly-liked song through the standard like plumbing (Navidrome star + Sync push) exactly as
    /// the manual like endpoint does. Additive only: an already-liked song keeps its date and is never
    /// re-enqueued, and no like is removed. Returns the number of songs newly liked.
    /// <para>
    /// Each song's <see cref="SpotifyLikeMirror"/> row then records that both sides hold the like, as the
    /// matched track. That makes a later unlike here stick, whether or not the like mirror is on: the track
    /// is still in Liked Songs, and without the row the next sweep would like the song again. It also keeps
    /// the mirror from saving a second release of a song matched by artist and title, and when the mirror is
    /// on, an unlike removes the track the like came from.
    /// </para>
    /// </summary>
    private async Task<int> AutoLikeMatchedSongsAsync(
        MusicHoarderDbContext db, Guid ownerId, string accountId, IReadOnlyCollection<(int SongId, string TrackId)> matches,
        DateTime pageReadAtUtc, DateTime now, CancellationToken ct)
    {
        // A like mirror sweep may be writing these rows, and the (owner, song) pair is unique.
        using var turn = await likeSweepGate.EnterAsync(ct);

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
        var tracksBySong = matches.Where(m => !unlikeWaiting.Contains(m.TrackId)).ToLookup(m => m.SongId, m => m.TrackId);
        var songIds = tracksBySong.Select(g => g.Key).ToList();

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId
                && s.DeletedAtUtc == null
                && songIds.Contains(s.Id)
                && !unlikeNotSent.Contains(s.Id))
            .ToListAsync(ct);

        if (songs.Count == 0)
            return 0;

        // Pages are read with whatever token is stored then, so a reconnect to another account during the
        // sweep would weigh this page against the wrong account's rows. Asked after the page was read, the
        // account is the page's own when it still matches the one the sweep began with.
        if ((await spotifyApi.BindLibraryAsync(ct)).AccountId != accountId)
            return 0;

        var toLike = songs.Where(s => s.LikedAtUtc == null).ToList();
        foreach (var song in toLike)
            song.LikedAtUtc = now;

        var loadedIds = songs.Select(s => s.Id).ToList();
        var mirrorBySong = await db.SpotifyLikeMirrors
            .IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId && loadedIds.Contains(m.SongId))
            .ToDictionaryAsync(m => m.SongId, ct);
        foreach (var song in songs)
        {
            if (!mirrorBySong.TryGetValue(song.Id, out var mirror))
            {
                mirror = new SpotifyLikeMirror { OwnerUserId = ownerId, SongId = song.Id };
                db.SpotifyLikeMirrors.Add(mirror);
            }

            var tracks = tracksBySong[song.Id];
            mirror.Agree(accountId, tracks.FirstOrDefault(t => t == song.SpotifyId) ?? tracks.First(), liked: true, DateTime.UtcNow);
        }

        await db.SaveChangesAsync(ct);
        if (toLike.Count == 0)
            return 0;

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

    public async Task<TrackIndex> LoadTrackIndexAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var index = await TrackIndex.LoadAsync(db, ownerLookup.OwnerUserId, ct);
        logger.LogDebug("Loaded {Count} library tracks for comparison", index.Entries.Count);
        return index;
    }
}
