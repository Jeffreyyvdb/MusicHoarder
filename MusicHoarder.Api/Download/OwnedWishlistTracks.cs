using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Finds the requests in a claimed batch that the owner already has, by looking at the library itself. The
/// Spotify match cache (<see cref="SpotifyTrackLibraryMatch"/>) cannot answer for a track that just arrived:
/// a like comes in under a Spotify id the cache has never seen, and the match sweep that fills it runs
/// every couple of hours, long after the downloader has claimed the item.
/// <para>
/// Only what a person asked for track by track is checked. An album-shaped request wants the copy on that
/// album even when the same song is here as a single, and a request pinned to a source URL wants that exact
/// video. Two rules prove ownership, and nothing weaker does:
/// </para>
/// <list type="bullet">
/// <item>A Spotify-keyed request: the match sweep's own <see cref="ComparisonMatchStatus.InLibrary"/> rule
/// (<see cref="SpotifyTrackLibraryMatcher.FindExactMatch"/>), so the downloader never skips anything the
/// sweep would have called only a possible match.</item>
/// <item>Any request with an ISRC: a song with the same ISRC and the same title as
/// <see cref="SpotifyTrackLibraryMatcher.VersionedTitle"/> reads it. The ISRC names the recording, and a
/// clean edit has its own, so the clean and explicit editions never share one. The title guards against an
/// ISRC that enrichment put on the wrong song, so it keeps every word but featuring credits and edition
/// labels: "Home - Part One" is not "Home - Part Two" even under one ISRC.</item>
/// </list>
/// <para>
/// Under either rule a song whose file was found to be a clean master or to have words muted
/// (<see cref="CleanEditCheck"/>) does not count: the owner does not have the recording as released. A match
/// on a copy that duplicate detection hid is linked to its keeper instead, the song the owner sees; when
/// that keeper is the censored one, the request is not owned and downloads.
/// </para>
/// </summary>
internal static class OwnedWishlistTracks
{
    /// <summary>
    /// Item id → the owner's song for each item of <paramref name="items"/> the library already has, as the
    /// keeper when the match is a copy duplicate detection hid.
    /// </summary>
    public static async Task<Dictionary<int, int>> FindAsync(
        MusicHoarderDbContext db, Guid ownerId, IReadOnlyCollection<WishlistItem> items, CancellationToken ct)
    {
        var owned = new Dictionary<int, int>();
        var checkable = items
            .Where(w => w.Origin == WishlistItemOrigin.UserRequested && w.SourceUrl == null)
            .ToList();
        if (checkable.Count == 0)
            return owned;

        var censored = await CensoredAsync(db, ownerId, ct);

        if (checkable.Any(w => w.SpotifyTrackId != null))
        {
            var index = await TrackIndex.LoadAsync(db, ownerId, ct);
            foreach (var item in checkable)
            {
                if (item.SpotifyTrackId is { } spotifyId
                    && SpotifyTrackLibraryMatcher.FindExactMatch(
                        spotifyId, item.Artist, item.Title, index, e => !censored.Contains(e.Id)) is { } match)
                    owned[item.Id] = match.Entry.Id;
            }
        }

        var byIsrc = checkable
            .Where(w => !owned.ContainsKey(w.Id))
            .Select(w => (Item: w, Isrc: ProviderIdentity.NormalizeIsrc(w.Isrc)))
            .Where(x => x.Isrc.Length > 0)
            .ToList();
        if (byIsrc.Count == 0)
            return await WithKeepersAsync(db, ownerId, owned, censored, ct);

        // Normalized in the query the way ProviderIdentity.NormalizeIsrc does it, so a stored " usa-aa0600002 "
        // still finds USAAA0600002.
        var isrcs = byIsrc.Select(x => x.Isrc).Distinct().ToList();
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId
                && s.DeletedAtUtc == null
                && s.Isrc != null
                && isrcs.Contains(s.Isrc.Trim().ToUpper().Replace("-", "")))
            // A duplicate detection hid is never the copy to link: its keeper is the song the owner sees.
            .OrderBy(s => s.IsDuplicate)
            .ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.Isrc, s.Title })
            .ToListAsync(ct);
        foreach (var (item, isrc) in byIsrc)
        {
            var title = SpotifyTrackLibraryMatcher.VersionedTitle(item.Title);
            if (title.Length == 0)
                continue;
            var song = songs.FirstOrDefault(s =>
                !censored.Contains(s.Id)
                && ProviderIdentity.NormalizeIsrc(s.Isrc) == isrc
                && SpotifyTrackLibraryMatcher.VersionedTitle(s.Title) == title);
            if (song is not null)
                owned[item.Id] = song.Id;
        }

        return await WithKeepersAsync(db, ownerId, owned, censored, ct);
    }

    // A match on a hidden copy moves to its keeper, or is dropped when the keeper the owner sees is censored.
    private static async Task<Dictionary<int, int>> WithKeepersAsync(
        MusicHoarderDbContext db, Guid ownerId, Dictionary<int, int> owned, HashSet<int> censored, CancellationToken ct)
    {
        var keepers = await HiddenCopyKeepersAsync(db, ownerId, owned.Values, ct);
        foreach (var (itemId, songId) in owned.ToList())
        {
            if (!keepers.TryGetValue(songId, out var keeper))
                continue;
            if (censored.Contains(keeper))
                owned.Remove(itemId);
            else
                owned[itemId] = keeper;
        }
        return owned;
    }

    /// <summary>
    /// The visible keeper of each of <paramref name="songIds"/> that duplicate detection hid, when that keeper
    /// is one of <paramref name="ownerId"/>'s live songs and not a censored copy. A skipped request linked to
    /// the hidden copy would promote it out of album fill and leave the keeper, the song the owner actually
    /// sees, where it was; a censored keeper is no better a link than the uncensored copy it hides.
    /// </summary>
    public static async Task<Dictionary<int, int>> KeepersAsync(
        MusicHoarderDbContext db, Guid ownerId, IEnumerable<int> songIds, CancellationToken ct)
    {
        var keepers = await HiddenCopyKeepersAsync(db, ownerId, songIds, ct);
        if (keepers.Count == 0)
            return keepers;
        var censored = await CensoredAsync(db, ownerId, ct);
        return keepers.Where(k => !censored.Contains(k.Value)).ToDictionary();
    }

    // Songs whose file was found to be a clean master or to have words muted.
    private static async Task<HashSet<int>> CensoredAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct) =>
        (await db.CleanEditChecks
            .IgnoreQueryFilters()
            .Where(c => c.OwnerUserId == ownerId
                && (c.Verdict == CleanEditVerdict.CleanMaster || c.Verdict == CleanEditVerdict.MutedWords))
            .Select(c => c.SongId)
            .ToListAsync(ct)).ToHashSet();

    private static async Task<Dictionary<int, int>> HiddenCopyKeepersAsync(
        MusicHoarderDbContext db, Guid ownerId, IEnumerable<int> songIds, CancellationToken ct)
    {
        var ids = songIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];
        return await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId
                && ids.Contains(s.Id)
                && s.IsDuplicate
                && s.DuplicateOf != null
                && s.DuplicateOf.OwnerUserId == ownerId
                && s.DuplicateOf.DeletedAtUtc == null)
            .ToDictionaryAsync(s => s.Id, s => s.DuplicateOfId!.Value, ct);
    }
}
