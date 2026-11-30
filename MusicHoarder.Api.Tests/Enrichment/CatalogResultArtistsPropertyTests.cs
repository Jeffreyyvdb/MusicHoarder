using CsCheck;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class CatalogResultArtistsPropertyTests
{
    private static readonly Gen<string> Name = Gen.Select(
        Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    // Track credits a catalog hands back: a featured guest, a collab, and a comma inside one name.
    private static readonly Gen<string> TrackCredit = Gen.OneOf(
        Name,
        Gen.Select(Name, Name, (a, b) => $"{a}, {b}"),
        Gen.Select(Name, Name, (a, b) => $"{a} feat. {b}"),
        Gen.Select(Name, Name, (a, b) => $"{a} & {b}"),
        Gen.Select(Name, Name, Name, (a, b, c) => $"{a}, The {b} & {c}"));

    [Fact]
    [Trait("Regression", "#205")]
    public void A_curated_album_artist_survives_any_track_credit_a_catalog_returns()
    {
        Gen.Select(Name, TrackCredit, TrackCredit.Null(), TrackCredit.Null())
            .Sample((albumArtist, songArtist, catalogArtist, catalogArtists) =>
            {
                var song = new SongMetadata
                {
                    SourcePath = "/x.mp3",
                    FileName = "x.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = songArtist,
                    AlbumArtist = albumArtist,
                };

                var resolved = CatalogResultArtists.Resolve(song, catalogArtist, catalogArtists);

                Assert.Equal(albumArtist, resolved.AlbumArtist);
            });
    }
}
