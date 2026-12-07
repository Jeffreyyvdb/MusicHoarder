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
/// <item>Any request with an ISRC: a song with the same ISRC and the same normalized title. The ISRC names
/// the recording, and a clean edit has its own, so the clean and explicit editions never share one. The
/// title guards against an ISRC that enrichment put on the wrong song. A song whose file was found to be a
/// clean master or to have words muted (<see cref="CleanEditCheck"/>) does not count, since the owner does
/// not have the recording as released then.</item>
/// </list>
/// </summary>
internal static class OwnedWishlistTracks
{
    /// <summary>Item id → the owner's song for each item of <paramref name="items"/> the library already has.</summary>
    public static async Task<Dictionary<int, int>> FindAsync(
        MusicHoarderDbContext db, Guid ownerId, IReadOnlyCollection<WishlistItem> items, CancellationToken ct)
    {
        var owned = new Dictionary<int, int>();
        var checkable = items
            .Where(w => w.Origin == WishlistItemOrigin.UserRequested && w.SourceUrl == null)
            .ToList();
        if (checkable.Count == 0)
            return owned;

        if (checkable.Any(w => w.SpotifyTrackId != null))
        {
            var index = await TrackIndex.LoadAsync(db, ownerId, ct);
            foreach (var item in checkable)
            {
                if (item.SpotifyTrackId is { } spotifyId
                    && SpotifyTrackLibraryMatcher.FindExactMatch(spotifyId, item.Artist, item.Title, index) is { } match)
                    owned[item.Id] = match.Entry.Id;
            }
        }

        var byIsrc = checkable
            .Where(w => !owned.ContainsKey(w.Id))
            .Select(w => (Item: w, Isrc: ProviderIdentity.NormalizeIsrc(w.Isrc)))
            .Where(x => x.Isrc.Length > 0)
            .ToList();
        if (byIsrc.Count == 0)
            return owned;

        var isrcs = byIsrc.Select(x => x.Isrc).Distinct().ToList();
        var censored = db.CleanEditChecks
            .IgnoreQueryFilters()
            .Where(c => c.Verdict == CleanEditVerdict.CleanMaster || c.Verdict == CleanEditVerdict.MutedWords)
            .Select(c => c.SongId);
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId
                && s.DeletedAtUtc == null
                && s.Isrc != null
                && isrcs.Contains(s.Isrc.ToUpper().Replace("-", ""))
                && !censored.Contains(s.Id))
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.Isrc, s.Title })
            .ToListAsync(ct);
        foreach (var (item, isrc) in byIsrc)
        {
            var title = TitleNormalizer.NormalizeForSearch(item.Title);
            if (title.Length == 0)
                continue;
            var song = songs.FirstOrDefault(s =>
                ProviderIdentity.NormalizeIsrc(s.Isrc) == isrc
                && TitleNormalizer.NormalizeForSearch(s.Title) == title);
            if (song is not null)
                owned[item.Id] = song.Id;
        }

        return owned;
    }
}
