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
            var (artists, _) = ArtistsAfter(writes);
            if (writes[^1].Artists is null)
                Assert.Null(artists);
        }, iter: 40);
    }

    [Fact]
    [Trait("Regression", "#242")]
    public void Re_tagging_an_m4a_leaves_exactly_the_last_written_artists()
    {
        WriteGen.Array[2, 4].Sample(writes => AssertExactly(writes[^1], ArtistsAfter(writes)), iter: 40);
    }

    // Another tagger's spelling of the atom name (TagLibSharp matches it in any case), and a file a
    // TagLibSharp multi-value write left with one copy of the atom per value.
    private static readonly Gen<string> AnyCaseOfArtists = Gen.Bool.Array[Artists.Length].Select(upper =>
        new string(Artists.Select((c, i) => upper[i] ? c : char.ToLowerInvariant(c)).ToArray()));

    [Fact]
    [Trait("Regression", "#242")]
    public void Re_tagging_an_m4a_replaces_every_artists_atom_the_file_already_had()
    {
        Gen.Select(AnyCaseOfArtists, Gen.Int[1, 100], WriteGen).Sample((spelling, copies, write) =>
        {
            var old = Enumerable.Range(1, copies).Select(i => $"Old {i}").ToArray();
            AssertExactly(write, ArtistsAfter([write], apple => apple.SetDashBoxes(Mean, spelling, old)));
        }, iter: 40);
    }

    private const string Mean = "com.apple.iTunes";
    private const string Artists = "ARTISTS";

    private static void AssertExactly(Write written, (string[]? Artists, int Atoms) after)
    {
        Assert.Equal(written.Artists?.Split("; "), after.Artists);
        Assert.Equal(written.Artists is null ? 0 : 1, after.Atoms);
    }

    private static (string[]? Artists, int Atoms) ArtistsAfter(Write[] writes, Action<TagLib.Mpeg4.AppleTag>? before = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mh-tagprop-{Guid.NewGuid():N}.m4a");
        File.Copy(Fixture, path);
        try
        {
            if (before is not null)
            {
                using var source = TagLib.File.Create(path);
                before((TagLib.Mpeg4.AppleTag)source.GetTag(TagLib.TagTypes.Apple, true));
                source.Save();
            }

            var writer = new TagLibLibraryTagWriter();
            foreach (var write in writes)
            {
                var song = Song(write);
                writer.WriteTagsAsync(path, song, AlbumIdentity.FromSong(song)).GetAwaiter().GetResult();
            }

            using var file = TagLib.File.Create(path);
            var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagLib.TagTypes.Apple);
            var atoms = apple.Count(box => box.BoxType == TagLib.ByteVector.FromString("----", TagLib.StringType.Latin1)
                && box.GetChild(TagLib.ByteVector.FromString("name", TagLib.StringType.Latin1)) is TagLib.Mpeg4.AppleAdditionalInfoBox name
                && string.Equals(name.Text, Artists, StringComparison.OrdinalIgnoreCase));
            return (apple.GetDashBoxes(Mean, Artists), atoms);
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
        CutShort.Sample((fixture, keep) => WithCopy(fixture, bytes => bytes[..(int)(bytes.Length * keep)], path =>
        {
            var opens = Record.Exception(() => TagLib.File.Create(path).Dispose()) is null;
            var error = WriteFixture(path, fixture);
            if (!opens)
                Assert.IsType<UnreadableAudioFileException>(error);
        }));
    }

    [Fact]
    [Trait("Regression", "#467")]
    public void A_file_cut_short_anywhere_is_either_tagged_or_refused_as_unreadable()
    {
        CutShort.Sample((fixture, keep) => WithCopy(fixture, bytes => bytes[..(int)(bytes.Length * keep)], path =>
        {
            var error = WriteFixture(path, fixture);
            Assert.True(error is null or UnreadableAudioFileException, $"{error?.GetType().Name}: {error?.Message}");
        }));
    }

    // One byte anywhere in the file replaced: a header, a box or block size, a tag, or audio.
    private static readonly Gen<(string Fixture, double At, byte Mask)> OneByteCorrupted = Gen.Select(
        Gen.OneOf("silence.mp3", "silence.flac", "silence.opus", "silence.m4a"), Gen.Double[0, 1], Gen.Byte[1, 255]);

    [Fact]
    [Trait("Regression", "#467")]
    public void A_file_with_any_one_byte_corrupted_is_either_tagged_or_refused_as_unreadable()
    {
        OneByteCorrupted.Sample((fixture, at, mask) => WithCopy(fixture, bytes =>
        {
            bytes[Math.Min((int)(bytes.Length * at), bytes.Length - 1)] ^= mask;
            return bytes;
        }, path =>
        {
            var error = WriteFixture(path, fixture);
            Assert.True(error is null or UnreadableAudioFileException, $"{error?.GetType().Name}: {error?.Message}");
        }), iter: 400);
    }

    private static Exception? WriteFixture(string path, string fixture)
    {
        var song = Song(Path.GetExtension(fixture));
        return Record.Exception(() => new TagLibLibraryTagWriter()
            .WriteTagsAsync(path, song, AlbumIdentity.FromSong(song)).GetAwaiter().GetResult());
    }

    private static void WithCopy(string fixture, Func<byte[], byte[]> change, Action<string> act)
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureDir, fixture));
        var path = Path.Combine(Path.GetTempPath(), $"mh-tagprop-{Guid.NewGuid():N}{Path.GetExtension(fixture)}");
        File.WriteAllBytes(path, change(bytes));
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
