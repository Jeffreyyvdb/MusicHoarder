using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Spotify's own save dates for the caller's library, loaded once per request.
///
/// <para>
/// Two sources, because neither is complete on its own. A <b>wishlist link</b> exists only for songs
/// the download pipeline touched, so a track that was already in the library — or whose like matched
/// a different file than the wishlist downloaded — has none. The <b>liked-songs match cache</b>
/// carries Spotify's added-at for every liked song, and is keyed two ways: by the song the sweep
/// matched (covers unenriched files), and by Spotify track id against the song's enriched
/// <c>SpotifyId</c>, because the cache re-points between duplicate copies as sweeps re-run and the id
/// join keeps every copy's date stable instead of only the currently-matched one.
/// </para>
///
/// <para>
/// Shared by <c>GET /songs</c> and <c>GET /api/albums</c> deliberately: the album grid's "Recently
/// added" and the track list's sort read the same dates, and two copies of this would let them
/// disagree about the same track.
/// </para>
/// </summary>
public sealed class SpotifySaveDates
{
    private readonly Dictionary<int, WishlistLink> _links;
    private readonly Dictionary<int, DateTime> _bySongId;
    private readonly Dictionary<string, DateTime> _bySpotifyId;
    private readonly Dictionary<(Guid OwnerId, string SpotifyTrackId), DateTime> _byOwnerAndSpotifyId;

    private SpotifySaveDates(
        Dictionary<int, WishlistLink> links,
        Dictionary<int, DateTime> bySongId,
        Dictionary<string, DateTime> bySpotifyId,
        Dictionary<(Guid OwnerId, string SpotifyTrackId), DateTime> byOwnerAndSpotifyId)
    {
        _links = links;
        _bySongId = bySongId;
        _bySpotifyId = bySpotifyId;
        _byOwnerAndSpotifyId = byOwnerAndSpotifyId;
    }

    private static readonly SpotifySaveDates Empty = new(
        new Dictionary<int, WishlistLink>(),
        new Dictionary<int, DateTime>(),
        new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<(Guid OwnerId, string SpotifyTrackId), DateTime>(OwnerSpotifyKeyComparer.Instance));

    /// <summary>
    /// Two small owner-scoped reads rather than a join per row — there are far fewer wishlist items
    /// than songs. Items that were <c>SkippedOwned</c> link too: that is how a track already in the
    /// library still reports the date it was liked on Spotify.
    /// </summary>
    /// <param name="allTenants">
    /// Bypass the ambient owner filter and read every real tenant's rows (the demo tenant excluded).
    /// For hosted-service scopes, where the current user is <see cref="Guid.Empty"/> and the filter
    /// would otherwise resolve to no rows at all.
    /// </param>
    /// <remarks>
    /// Both library lists call this, and both answer <c>304</c> from <see cref="LibraryChangeStamp"/>:
    /// it covers the caller's wishlist sources, their items that link a song, the tracks their sources
    /// list, and their liked-songs matches that carry a date: the reads below, filter for filter.
    /// Widen one of them, or read another table, and the stamp has to follow.
    /// </remarks>
    public static async Task<SpotifySaveDates> LoadAsync(MusicHoarderDbContext db, CancellationToken ct, bool allTenants = false)
    {
        IQueryable<WishlistSource> sourceRows = db.WishlistSources.AsNoTracking();
        IQueryable<WishlistItem> itemRows = db.WishlistItems.AsNoTracking();
        IQueryable<SpotifyTrackLibraryMatch> matchRows = db.SpotifyTrackLibraryMatches.AsNoTracking();
        IQueryable<WishlistSourceTrack> listingRows = db.WishlistSourceTracks.AsNoTracking();
        if (allTenants)
        {
            sourceRows = sourceRows.IgnoreQueryFilters();
            itemRows = itemRows.IgnoreQueryFilters().ExcludingDemoTenant();
            matchRows = matchRows.IgnoreQueryFilters();
            listingRows = listingRows.IgnoreQueryFilters();
        }

        var sources = await sourceRows
            .Select(s => new SourceRow(s.Id, s.OwnerUserId, s.SourceType, s.Name, s.TracksRecordedAtUtc != null))
            .ToDictionaryAsync(s => s.Id, ct);

        var items = await itemRows
            .Where(w => w.DownloadedSongId != null)
            .Select(w => new ItemRow(w.Id, w.OwnerUserId, w.DownloadedSongId!.Value, w.WishlistSourceId, w.SpotifyTrackId, w.SpotifyAddedAtUtc, w.SourceUrl, w.Origin, w.Album))
            .ToListAsync(ct);

        var listings = await LoadListingsAsync(listingRows, sources, items, ct);

        var likedRows = await matchRows
            .Where(m => m.Source == SpotifyLibraryComparisonService.SourceLikedSync
                && m.SpotifyAddedAtUtc != null)
            .Select(m => new LikedMatchRow(m.OwnerUserId, m.SpotifyTrackId, m.MatchedSongId, m.SpotifyAddedAtUtc!.Value))
            .ToListAsync(ct);

        return Build(sources, items, listings, likedRows);
    }

    /// <summary>
    /// Request-scoped counterpart to <see cref="LoadAsync"/> for small batches of songs (such as
    /// <see cref="SongProvenanceService"/>): reads only the wishlist items, source listings, and
    /// liked-sync matches relevant to <paramref name="songIds"/> and <paramref name="spotifyTrackIds"/>,
    /// using the ambient owner filter and dedicated indexes instead of scanning the owner's library.
    /// </summary>
    public static async Task<SpotifySaveDates> LoadForSongsAsync(
        MusicHoarderDbContext db,
        IEnumerable<int> songIds,
        IEnumerable<string?> spotifyTrackIds,
        CancellationToken ct)
    {
        var songIdList = songIds.Distinct().ToList();
        var trackIdSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in spotifyTrackIds)
        {
            if (!string.IsNullOrEmpty(id))
                trackIdSet.Add(id);
        }

        if (songIdList.Count == 0 && trackIdSet.Count == 0)
            return Empty;

        var items = songIdList.Count == 0
            ? []
            : await db.WishlistItems
                .AsNoTracking()
                .Where(w => w.DownloadedSongId != null && songIdList.Contains(w.DownloadedSongId.Value))
                .Select(w => new ItemRow(w.Id, w.OwnerUserId, w.DownloadedSongId!.Value, w.WishlistSourceId, w.SpotifyTrackId, w.SpotifyAddedAtUtc, w.SourceUrl, w.Origin, w.Album))
                .ToListAsync(ct);

        var itemSourceIds = items
            .Where(w => w.WishlistSourceId != null)
            .Select(w => w.WishlistSourceId!.Value)
            .Distinct()
            .ToList();

        var sources = itemSourceIds.Count == 0
            ? new Dictionary<int, SourceRow>()
            : await db.WishlistSources
                .AsNoTracking()
                .Where(s => itemSourceIds.Contains(s.Id) || s.SourceType == WishlistSourceType.LikedSongs)
                .Select(s => new SourceRow(s.Id, s.OwnerUserId, s.SourceType, s.Name, s.TracksRecordedAtUtc != null))
                .ToDictionaryAsync(s => s.Id, ct);

        var listings = await LoadListingsAsync(
            db.WishlistSourceTracks.AsNoTracking(), sources, items, ct);

        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.SpotifyTrackId))
                trackIdSet.Add(item.SpotifyTrackId);
        }

        var trackIdList = trackIdSet.ToList();
        var baseMatches = db.SpotifyTrackLibraryMatches
            .AsNoTracking()
            .Where(m => m.Source == SpotifyLibraryComparisonService.SourceLikedSync
                && m.SpotifyAddedAtUtc != null);

        List<LikedMatchRow> likedRows;
        if (songIdList.Count > 0 && trackIdList.Count > 0)
        {
            likedRows = await baseMatches
                .Where(m => (m.MatchedSongId != null && songIdList.Contains(m.MatchedSongId.Value))
                    || trackIdList.Contains(m.SpotifyTrackId))
                .Select(m => new LikedMatchRow(m.OwnerUserId, m.SpotifyTrackId, m.MatchedSongId, m.SpotifyAddedAtUtc!.Value))
                .ToListAsync(ct);
        }
        else if (songIdList.Count > 0)
        {
            likedRows = await baseMatches
                .Where(m => m.MatchedSongId != null && songIdList.Contains(m.MatchedSongId.Value))
                .Select(m => new LikedMatchRow(m.OwnerUserId, m.SpotifyTrackId, m.MatchedSongId, m.SpotifyAddedAtUtc!.Value))
                .ToListAsync(ct);
        }
        else
        {
            likedRows = await baseMatches
                .Where(m => trackIdList.Contains(m.SpotifyTrackId))
                .Select(m => new LikedMatchRow(m.OwnerUserId, m.SpotifyTrackId, m.MatchedSongId, m.SpotifyAddedAtUtc!.Value))
                .ToListAsync(ct);
        }

        return Build(sources, items, listings, likedRows);
    }

    /// <summary>
    /// Owner-scoped counterpart to <see cref="LoadAsync"/> that reads provenance only for a bounded
    /// set of songs (for hosted sweeps that have already narrowed candidates in SQL).
    /// </summary>
    public static async Task<SpotifySaveDates> LoadForOwnerSongsAsync(
        MusicHoarderDbContext db,
        Guid ownerId,
        IEnumerable<int> songIds,
        IEnumerable<string?> spotifyIds,
        CancellationToken ct)
    {
        var songIdList = songIds.Distinct().ToList();
        if (songIdList.Count == 0)
            return Empty;

        var items = await db.WishlistItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ExcludingDemoTenant()
            .Where(w => w.OwnerUserId == ownerId
                && w.DownloadedSongId != null
                && songIdList.Contains(w.DownloadedSongId.Value))
            .Select(w => new ItemRow(w.Id, w.OwnerUserId, w.DownloadedSongId!.Value, w.WishlistSourceId, w.SpotifyTrackId, w.SpotifyAddedAtUtc, w.SourceUrl, w.Origin, w.Album))
            .ToListAsync(ct);

        var sources = items.Count == 0
            ? new Dictionary<int, SourceRow>()
            : await db.WishlistSources
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.OwnerUserId == ownerId)
                .Select(s => new SourceRow(s.Id, s.OwnerUserId, s.SourceType, s.Name, s.TracksRecordedAtUtc != null))
                .ToDictionaryAsync(s => s.Id, ct);

        var listings = await LoadListingsAsync(
            db.WishlistSourceTracks.IgnoreQueryFilters().AsNoTracking(), sources, items, ct);

        var allSpotifyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in spotifyIds)
        {
            if (!string.IsNullOrEmpty(id))
                allSpotifyIds.Add(id);
        }
        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.SpotifyTrackId))
                allSpotifyIds.Add(item.SpotifyTrackId);
        }

        var matchBase = db.SpotifyTrackLibraryMatches
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(m => m.OwnerUserId == ownerId
                && m.Source == SpotifyLibraryComparisonService.SourceLikedSync
                && m.SpotifyAddedAtUtc != null);

        var likedRows = allSpotifyIds.Count == 0
            ? await matchBase
                .Where(m => m.MatchedSongId != null && songIdList.Contains(m.MatchedSongId.Value))
                .Select(m => new LikedMatchRow(m.OwnerUserId, m.SpotifyTrackId, m.MatchedSongId, m.SpotifyAddedAtUtc!.Value))
                .ToListAsync(ct)
            : await matchBase
                .Where(m => (m.MatchedSongId != null && songIdList.Contains(m.MatchedSongId.Value))
                    || allSpotifyIds.Contains(m.SpotifyTrackId))
                .Select(m => new LikedMatchRow(m.OwnerUserId, m.SpotifyTrackId, m.MatchedSongId, m.SpotifyAddedAtUtc!.Value))
                .ToListAsync(ct);

        return Build(sources, items, listings, likedRows);
    }

    private static bool MayMove(int? sourceId, Dictionary<int, SourceRow> sources) =>
        sourceId is { } id
        && sources.TryGetValue(id, out var s)
        && s.Recorded
        && s.SourceType != WishlistSourceType.LikedSongs;

    private static async Task<List<ItemListing>> LoadListingsAsync(
        IQueryable<WishlistSourceTrack> listingRows,
        Dictionary<int, SourceRow> sources,
        List<ItemRow> items,
        CancellationToken ct)
    {
        // An item can move to Liked Songs only from a source that was read in full and is not Liked
        // Songs itself. An item with no source stays put: a deleted source and a pasted Spotify link
        // leave the same row behind. Only movable items' listings are read, and none when no Liked
        // Songs is synced at all.
        var candidateIds = sources.Values.Any(s => s.SourceType == WishlistSourceType.LikedSongs)
            ? items.Where(w => w.SpotifyTrackId != null && MayMove(w.WishlistSourceId, sources)).Select(w => w.Id).ToList()
            : [];

        return candidateIds.Count == 0
            ? []
            : await listingRows
                .Where(t => candidateIds.Contains(t.WishlistItemId))
                .Select(t => new ItemListing(t.WishlistItemId, t.WishlistSourceId))
                .ToListAsync(ct);
    }

    private static SpotifySaveDates Build(
        Dictionary<int, SourceRow> sources,
        List<ItemRow> items,
        List<ItemListing> listings,
        List<LikedMatchRow> likedRows)
    {
        var listedBy = listings.ToLookup(t => t.ItemId, t => t.SourceId);

        var byOwnerAndSpotifyId = likedRows
            .GroupBy(m => (m.OwnerUserId, m.SpotifyTrackId), OwnerSpotifyKeyComparer.Instance)
            .ToDictionary(g => g.Key, g => g.Min(m => m.AddedAt), OwnerSpotifyKeyComparer.Instance);

        var links = items
            .GroupBy(w => w.SongId)
            .ToDictionary(
                g => g.Key,
                g => SongOriginResolver.Best(g.Select(w =>
                {
                    var sourceId = w.WishlistSourceId;
                    var addedAt = w.SpotifyAddedAtUtc;
                    // The item stays credited to the source that first listed it, even after that
                    // source drops the track. When the owner's Liked Songs lists it instead, the like
                    // is what keeps it here. The item's date is when it joined the old source, not a
                    // save date, so the like's date from the match cache replaces it: the one keyed by
                    // this item's track, since the song's own id may differ from it.
                    // Three things must hold. The old source was read in full at least once, or its
                    // silence says nothing (MayMove). The liked sweep still has the like, because the
                    // Liked Songs listing is only as fresh as that source's last sync and an unlike the
                    // sweep confirmed must win. And the Liked Songs source is the item's owner's.
                    if (MayMove(sourceId, sources)
                        && !listedBy[w.Id].Contains(sourceId!.Value)
                        && w.SpotifyTrackId is { } trackId
                        && byOwnerAndSpotifyId.TryGetValue((w.OwnerUserId, trackId), out var likedAt))
                    {
                        var likedSourceId = listedBy[w.Id].FirstOrDefault(l =>
                            sources.TryGetValue(l, out var s)
                            && s.SourceType == WishlistSourceType.LikedSongs
                            && s.OwnerUserId == w.OwnerUserId);
                        if (likedSourceId != 0)
                        {
                            sourceId = likedSourceId;
                            addedAt = likedAt;
                        }
                    }
                    var source = sourceId is { } sid && sources.TryGetValue(sid, out var found)
                        ? ((WishlistSourceType?)found.SourceType, found.Name)
                        : (null, null);
                    return new WishlistLink(source.Item1, source.Item2, w.SourceUrl, addedAt, w.Origin, w.Album);
                })));

        var bySongId = likedRows
            .Where(m => m.MatchedSongId != null)
            .GroupBy(m => m.MatchedSongId!.Value)
            .ToDictionary(g => g.Key, g => g.Min(m => m.AddedAt));
        var bySpotifyId = likedRows
            .GroupBy(m => m.SpotifyTrackId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(m => m.AddedAt), StringComparer.OrdinalIgnoreCase);

        return new SpotifySaveDates(links, bySongId, bySpotifyId, byOwnerAndSpotifyId);
    }

    /// <summary>The wishlist link that best describes a song, for provenance resolution. Null when
    /// nothing points at it.</summary>
    public WishlistLink? LinkFor(int songId) =>
        _links.TryGetValue(songId, out var link) ? link : null;

    /// <summary>
    /// The song's Spotify save date: the earliest of the wishlist link's date and both match-cache
    /// keys. Both are Spotify timestamps, and the earliest is the real "when did I save this" moment.
    /// </summary>
    /// <param name="linkAdded">
    /// The date from the resolved origin. Callers pass the link's date for "Spotify knows about
    /// this", and only a Liked-Songs link's date for "I saved this" — a playlist add carries a date
    /// too, and letting it through would make a track the user never saved read as liked.
    /// </param>
    public DateTime? SaveDateFor(int songId, string? spotifyId, DateTime? linkAdded)
    {
        var bySong = _bySongId.TryGetValue(songId, out var songDate) ? songDate : (DateTime?)null;
        var byId = spotifyId is not null && _bySpotifyId.TryGetValue(spotifyId, out var idDate)
            ? idDate
            : (DateTime?)null;
        return Earliest(Earliest(linkAdded, bySong), byId);
    }

    /// <summary>
    /// Owner-scoped counterpart to <see cref="SaveDateFor(int, string?, DateTime?)"/> for callers
    /// that loaded with <c>allTenants: true</c>: matches by <paramref name="spotifyId"/> only against
    /// <paramref name="ownerUserId"/>'s own liked-songs rows, so one account's like cannot spill onto
    /// another account's copy of the same recording.
    /// </summary>
    public DateTime? SaveDateFor(Guid ownerUserId, int songId, string? spotifyId, DateTime? linkAdded)
    {
        var bySong = _bySongId.TryGetValue(songId, out var songDate) ? songDate : (DateTime?)null;
        var byId = spotifyId is not null
            && _byOwnerAndSpotifyId.TryGetValue((ownerUserId, spotifyId), out var idDate)
            ? idDate
            : (DateTime?)null;
        return Earliest(Earliest(linkAdded, bySong), byId);
    }

    private static DateTime? Earliest(DateTime? a, DateTime? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    private readonly record struct SourceRow(int Id, Guid OwnerUserId, WishlistSourceType SourceType, string Name, bool Recorded);

    private readonly record struct ItemRow(
        int Id,
        Guid OwnerUserId,
        int SongId,
        int? WishlistSourceId,
        string? SpotifyTrackId,
        DateTime? SpotifyAddedAtUtc,
        string? SourceUrl,
        WishlistItemOrigin Origin,
        string? Album);

    private readonly record struct LikedMatchRow(Guid OwnerUserId, string SpotifyTrackId, int? MatchedSongId, DateTime AddedAt);

    private readonly record struct ItemListing(int ItemId, int SourceId);

    private sealed class OwnerSpotifyKeyComparer : IEqualityComparer<(Guid OwnerId, string SpotifyTrackId)>
    {
        public static readonly OwnerSpotifyKeyComparer Instance = new();

        public bool Equals((Guid OwnerId, string SpotifyTrackId) x, (Guid OwnerId, string SpotifyTrackId) y) =>
            x.OwnerId == y.OwnerId
            && string.Equals(x.SpotifyTrackId, y.SpotifyTrackId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((Guid OwnerId, string SpotifyTrackId) obj) =>
            HashCode.Combine(obj.OwnerId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SpotifyTrackId));
    }
}
