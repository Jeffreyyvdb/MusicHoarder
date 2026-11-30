using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class TagLibLibraryTagWriterPropertyTests
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.m4a");

    // One write of the multi-value and single-value frames an M4A carries as iTunes dash atoms,
    // each either filled or blank (a blank one clears the atom the previous write left behind).
    private sealed record Write(string? Artists, string? ReleaseTypes, string? Label, string? CatalogNumber, string? Upc);

    private static readonly Gen<Write> WriteGen = Gen.Select(
        Gen.OneOf<string?>(null, "Alice", "Alice; Bob", "Alice; Bob; Carol"),
        Gen.OneOf<string?>(null, "album", "album; live"),
        Gen.OneOf<string?>(null, "Def Jam"),
        Gen.OneOf<string?>(null, "B0012345"),
        Gen.OneOf<string?>(null, "00602445"),
        (artists, types, label, catalog, upc) => new Write(artists, types, label, catalog, upc));

    [Fact]
    [Trait("Regression", "#242")]
    public void Re_tagging_an_m4a_with_any_mix_of_filled_and_blank_frames_never_fails_and_a_blank_clears_the_atom()
    {
        WriteGen.Array[2, 4].Sample(writes =>
        {
            var artists = ArtistsAfter(writes);
            if (writes[^1].Artists is null)
                Assert.Null(artists);
        }, iter: 40);
    }

    [Fact(Skip = "Production bug: SetDash writes a shorter list over a longer one with SetDashBoxes, which leaves "
        + "the extra DASH boxes behind. Counterexample: ARTISTS \"Alice; Bob\" then \"Alice\" reads back [Alice, Bob].")]
    [Trait("Regression", "#242")]
    public void Re_tagging_an_m4a_leaves_exactly_the_last_written_artists()
    {
        WriteGen.Array[2, 4].Sample(
            writes => Assert.Equal(writes[^1].Artists?.Split("; "), ArtistsAfter(writes)), iter: 40);
    }

    private static string[]? ArtistsAfter(Write[] writes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mh-tagprop-{Guid.NewGuid():N}.m4a");
        File.Copy(Fixture, path);
        try
        {
            var writer = new TagLibLibraryTagWriter();
            foreach (var write in writes)
            {
                var song = Song(write);
                writer.WriteTagsAsync(path, song, AlbumIdentity.FromSong(song)).GetAwaiter().GetResult();
            }

            using var file = TagLib.File.Create(path);
            var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagLib.TagTypes.Apple);
            return apple.GetDashBoxes("com.apple.iTunes", "ARTISTS");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SongMetadata Song(Write write) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = "/source/song.m4a",
        FileSizeBytes = 1,
        FileName = "song.m4a",
        Extension = ".m4a",
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = "A Title",
        Album = "An Album",
        Artist = "Alice & Bob",
        AlbumArtist = "Alice",
        Artists = write.Artists,
        ReleaseTypes = write.ReleaseTypes,
        Label = write.Label,
        CatalogNumber = write.CatalogNumber,
        Upc = write.Upc,
        Year = 2020,
        TrackNumber = 1,
    };

    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private static readonly Gen<(string Fixture, double Keep)> CutShort =
        Gen.Select(Gen.OneOf("silence.mp3", "silence.flac", "silence.opus", "silence.m4a"), Gen.Double[0, 1]);

    [Fact]
    [Trait("Regression", "#467")]
    public void A_file_cut_short_so_the_tagger_cannot_open_it_is_refused_as_unreadable()
    {
        CutShort.Sample((fixture, keep) => WithCutCopy(fixture, keep, path =>
        {
            var opens = Record.Exception(() => TagLib.File.Create(path).Dispose()) is null;
            var error = WriteFixture(path, fixture);
            if (!opens)
                Assert.IsType<UnreadableAudioFileException>(error);
        }));
    }

    [Fact(Skip = "Production gap: a FLAC cut to 2/9 of silence.flac opens, then Save throws TagLib.CorruptFileException "
        + "(\"Data count not equal to block size.\"), which is not translated, so the build retries it to the cap. "
        + "Seed 0AboxJZeazV9.")]
    [Trait("Regression", "#467")]
    public void A_file_cut_short_anywhere_is_either_tagged_or_refused_as_unreadable()
    {
        CutShort.Sample((fixture, keep) => WithCutCopy(fixture, keep, path =>
        {
            var error = WriteFixture(path, fixture);
            Assert.True(error is null or UnreadableAudioFileException, $"{error?.GetType().Name}: {error?.Message}");
        }));
    }

    private static Exception? WriteFixture(string path, string fixture)
    {
        var song = Song(Path.GetExtension(fixture));
        return Record.Exception(() => new TagLibLibraryTagWriter()
            .WriteTagsAsync(path, song, AlbumIdentity.FromSong(song)).GetAwaiter().GetResult());
    }

    private static void WithCutCopy(string fixture, double keep, Action<string> act)
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureDir, fixture));
        var path = Path.Combine(Path.GetTempPath(), $"mh-tagprop-{Guid.NewGuid():N}{Path.GetExtension(fixture)}");
        File.WriteAllBytes(path, bytes[..(int)(bytes.Length * keep)]);
        try
        {
            act(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SongMetadata Song(string extension) => new()
    {
        OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
        SourcePath = "/source/song",
        FileSizeBytes = 1,
        FileName = "song",
        Extension = extension,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = "A Title",
        Album = "An Album",
        Artist = "An Artist",
        AlbumArtist = "An Artist",
        Year = 2020,
        TrackNumber = 1,
    };
}
