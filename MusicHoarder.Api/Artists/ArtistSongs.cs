using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Artists;

/// <summary>Loads the songs of one artist that a discography decision reads.</summary>
public static class ArtistSongs
{
    /// <summary>
    /// The live, non-duplicate songs credited to <paramref name="artistName"/> in <paramref name="songs"/>
    /// — which the caller scopes: the ambient owner filter in a request, an explicit owner in the
    /// background. Filters in SQL on the indexed normalized primary artist key and credit array (which
    /// apply the same <see cref="TitleNormalizer.NormalizeForSearch"/> folding as
    /// <see cref="ArtistDiscography.IsByArtist"/>), then verifies with
    /// <see cref="ArtistDiscography.IsByArtist"/> on the returned rows.
    /// </summary>
    public static async Task<List<ArtistSongFacts>> LoadAsync(
        IQueryable<SongMetadata> songs, string artistName, CancellationToken ct)
    {
        var key = TitleNormalizer.NormalizeForSearch(artistName);
        if (key.Length == 0) return [];

        var rows = await Query(songs, key).ToListAsync(ct);

        return rows.Where(s => ArtistDiscography.IsByArtist(s, key)).ToList();
    }

    internal static IQueryable<ArtistSongFacts> Query(IQueryable<SongMetadata> songs, string key) =>
        songs
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && (s.NormalizedArtistKey == key
                    || (s.NormalizedArtistCredits != null && s.NormalizedArtistCredits.Contains(key))))
            .Select(s => new ArtistSongFacts(
                s.Id, s.Title, s.Album, s.AlbumArtist, s.Artist, s.Artists, s.MusicBrainzId,
                s.DiscNumber, s.TrackNumber, s.AcquisitionIntent));
}
