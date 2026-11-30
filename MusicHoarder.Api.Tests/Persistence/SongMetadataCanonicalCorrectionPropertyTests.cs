using CsCheck;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public class SongMetadataCanonicalCorrectionPropertyTests
{
    private static readonly DestinationPathResolver Resolver = new(Microsoft.Extensions.Options.Options.Create(
        new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }));

    private static readonly Gen<string> Name = Gen.Select(
        Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    // How providers spell one album artist: as is, with an honorific, or with a "The".
    private static readonly Gen<Func<string, string>> Spelling = Gen.OneOf<Func<string, string>>(
        name => name, name => "Ms. " + name, name => "The " + name, name => name.ToUpperInvariant());

    [Fact]
    [Trait("Regression", "#208")]
    public void Every_spelling_of_an_album_artist_converges_onto_the_canonical_album_folder()
    {
        var track = Gen.Select(Spelling, Gen.Int[2000, 2005].Nullable(), Gen.Int[1, 20]);
        Gen.Select(Name, Name, track.Array[2, 8], Gen.Int[2000, 2005])
            .Sample((artist, album, tracks, canonicalYear) =>
            {
                var songs = tracks.Select((t, i) => Song(t.Item1(artist), album, t.Item2, t.Item3, i)).ToList();

                foreach (var song in songs)
                    song.ApplyCanonicalCorrection(album, artist, canonicalYear, song.TrackNumber, 1);

                Assert.Single(songs.Select(Resolver.ResolveDirectory).Distinct(StringComparer.Ordinal));
                Assert.All(songs, song => Assert.Empty(song.ApplyCanonicalCorrection(album, artist, canonicalYear, song.TrackNumber, 1)));
            });
    }

    private static SongMetadata Song(string albumArtist, string album, int? year, int track, int index) => new()
    {
        SourcePath = $"/source/{index}.flac",
        FileName = $"{index}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        EnrichmentStatus = EnrichmentStatus.Matched,
        Artist = albumArtist,
        AlbumArtist = albumArtist,
        Album = album,
        Title = $"Track {index}",
        TrackNumber = track,
        DiscNumber = 1,
        Year = year,
    };
}
