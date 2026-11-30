using CsCheck;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class DestinationPathResolverPropertyTests
{
    private const string DestinationRoot = "/dest-root";

    private static readonly Gen<string> Word =
        Gen.String[Gen.Char['a', 'z'], 2, 8].Select(s => char.ToUpperInvariant(s[0]) + s[1..]);

    private static readonly Gen<string> ArtistName =
        Gen.Select(Word, Word, Gen.Bool, (a, b, two) => two ? $"{a} {b}" : a)
            .Where(name => !DestinationPathResolver.IsVariousArtistsSentinel(name));

    [Fact]
    [Trait("Regression", "#143")]
    public void A_compilation_flagged_track_with_a_named_album_artist_files_under_that_artist()
    {
        var resolver = new DestinationPathResolver(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = DestinationRoot,
        }));

        Gen.Select(ArtistName, Word, Word)
            .Sample((albumArtist, album, title) =>
            {
                var song = new SongMetadata
                {
                    OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
                    SourcePath = "/source/x.mp3",
                    FileName = "x.mp3",
                    Extension = ".mp3",
                    FileSizeBytes = 1,
                    LastModifiedUtc = DateTime.UtcNow,
                    IndexedAtUtc = DateTime.UtcNow,
                    Artist = albumArtist,
                    AlbumArtist = albumArtist,
                    Album = album,
                    Title = title,
                    IsCompilation = true,
                };

                var path = resolver.ResolvePath(song);

                Assert.StartsWith(Path.Combine(DestinationRoot, albumArtist) + Path.DirectorySeparatorChar, path);
            });
    }
}
