using CsCheck;
using MusicHoarder.Api.Auth;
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

    private static readonly DestinationPathResolver Resolver = new(Microsoft.Extensions.Options.Options.Create(
        new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }));


    [Fact]
    [Trait("Regression", "#379")]
    public void Titleless_tracks_of_one_album_with_distinct_file_names_never_share_a_destination()
    {
        var stems = Gen.String[Gen.Char['a', 'z'], 1, 20].HashSet[2, 8];
        Gen.Select(Word, Word, stems, Gen.OneOf<string?>(null, "", "   "), Gen.Bool)
            .Sample((artist, album, fileStems, blankTitle, unreleased) =>
            {
                var paths = fileStems
                    .Select(stem => Song(artist, album, stem + ".mp3", blankTitle, unreleased))
                    .Select(song => Resolver.ResolvePath(song))
                    .ToList();

                Assert.Equal(paths.Count, paths.Distinct(StringComparer.Ordinal).Count());
            });
    }

    [Fact]
    [Trait("Regression", "#331")]
    public void Tracks_of_one_album_whose_years_and_releases_drift_resolve_to_one_folder_whatever_the_batch()
    {
        var member = Gen.Select(Gen.Int[1990, 1995].Nullable(), Gen.OneOf<string?>(null, "rel-a", "rel-b"), Gen.Int[1, 20]);
        Gen.Select(Word, Word, member.Array[2, 10], Gen.Int[0, int.MaxValue])
            .Sample((artist, album, members, seed) =>
            {
                var songs = members
                    .Select((m, i) =>
                    {
                        var song = Song(artist, album, $"t{i}.mp3", $"Track {i}", unreleased: false);
                        song.Year = m.Item1;
                        song.MusicBrainzReleaseId = m.Item2;
                        song.TrackNumber = m.Item3;
                        return song;
                    })
                    .ToList();

                var group = Assert.Single(songs.GroupBy(AlbumGroupKey.For));
                var random = new Random(seed);
                var shuffled = group.OrderBy(_ => random.Next()).ToList();
                var identity = new AlbumIdentityReconciler().Reconcile(shuffled);

                var folders = songs
                    .Select(song => Path.GetDirectoryName(Resolver.ResolvePath(song, identity)))
                    .Distinct(StringComparer.Ordinal);
                Assert.Single(folders);
                Assert.Equal(identity, new AlbumIdentityReconciler().Reconcile(songs));
            });
    }

    [Fact]
    [Trait("Regression", "8da3a868")]
    public void Whatever_the_tags_say_a_resolved_path_stays_strictly_inside_the_destination_root()
    {
        var tag = Gen.String[Gen.OneOf('.', '.', '/', '\\', ' ', 'a'), 0, 5];
        Gen.Select(tag, tag, tag, Gen.Bool)
            .Sample((artist, album, title, unreleased) =>
            {
                var resolved = Path.GetFullPath(Resolver.ResolvePath(Song(artist, album, "t.mp3", title, unreleased)));

                Assert.StartsWith("/dest/", resolved, StringComparison.Ordinal);
                Assert.DoesNotContain(resolved.Split('/'), segment => segment is "." or "..");
            });
    }

    private static SongMetadata Song(string artist, string album, string fileName, string? title, bool unreleased) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/source/{fileName}",
        FileName = fileName,
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = artist,
        AlbumArtist = artist,
        Album = album,
        Title = title,
        IsUnreleased = unreleased,
        EnrichmentStatus = EnrichmentStatus.Matched,
    };
}
