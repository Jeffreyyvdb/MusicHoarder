using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class TrackFileNameFormatTests
{
    private const string Album = "/dest/Artist/2026 - Album";

    [Theory]
    [InlineData(TrackFileNameFormat.Numbered, "2-03 - Song.mp3")]
    [InlineData(TrackFileNameFormat.TitleOnly, "Song.mp3")]
    public void ResolvePath_NamesTheFileInTheFormat_InTheSameFolder(TrackFileNameFormat format, string expected)
    {
        var song = Song("a", "Song", track: 3, disc: 2);

        IDestinationPathResolver resolver = new DestinationPathResolver(Options());

        Assert.Equal($"{Album}/{expected}", resolver.ResolvePath(song, null, format));
    }

    [Fact]
    public async Task TitleOnly_KeepsBothTracks_WhenTwoOfOneAlbumShareATitle()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var second = Add(db, files, Song("disc2", "Intro", track: 1, disc: 2));
        var first = Add(db, files, Song("disc1", "Intro", track: 1, disc: 1));
        var other = Add(db, files, Song("other", "Song", track: 2, disc: 1));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, first, $"{Album}/Intro.mp3");
        AssertBuilt(files, second, $"{Album}/2-01 - Intro.mp3");
        AssertBuilt(files, other, $"{Album}/Song.mp3");
    }

    [Fact]
    public async Task TitleOnly_NumbersALaterTrack_WhenABuiltOneHasTheName_EvenInAnotherCase()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var built = Add(db, files, Song("built", "INTRO", track: 7));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        var later = Add(db, files, Song("later", "Intro", track: 1));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, built, $"{Album}/INTRO.mp3");
        AssertBuilt(files, later, $"{Album}/1-01 - Intro.mp3");
    }

    [Fact]
    public async Task TitleOnly_DoesNotOverwriteTheFileOfATrackWaitingToBeRebuilt()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var later = Add(db, files, Song("later", "Intro", track: 1));
        var waiting = Add(db, files, Song("waiting", "Intro", track: 7));
        waiting.MarkBuildDone($"{Album}/Intro.mp3");
        waiting.ResetLibraryBuild();
        files.AddFile($"{Album}/Intro.mp3", new MockFileData("waiting"));
        await db.SaveChangesAsync();

        // Only the later track is in this batch.
        await BuildAsync(db, files, batchSize: 1);

        AssertBuilt(files, later, $"{Album}/1-01 - Intro.mp3");
        Assert.Equal("waiting", files.File.ReadAllText($"{Album}/Intro.mp3"));
    }

    [Fact]
    public async Task TitleOnly_StillRetiresASecondCopyOfTheSameTrack()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var small = Add(db, files, Song("small", "Song", track: 1));
        var big = Add(db, files, Song("bigger-file", "Song", track: 1));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, big, $"{Album}/Song.mp3");
        Assert.Equal(big.Id, small.DuplicateOfId);
    }

    [Fact]
    public async Task ChangingTheFormat_RenamesTheBuiltFiles_AndSettles()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var first = Add(db, files, Song("disc1", "Intro", track: 1, disc: 1));
        var second = Add(db, files, Song("disc2", "Intro", track: 1, disc: 2));
        var song = Add(db, files, Song("song", "Song", track: 2, disc: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        AssertBuilt(files, song, $"{Album}/1-02 - Song.mp3");
        Assert.Equal(0, await SweepAsync(db, TrackFileNameFormat.Numbered));

        Assert.Equal(3, await SweepAsync(db, TrackFileNameFormat.TitleOnly));
        // Queued songs stay in the library until their file is rebuilt.
        Assert.All(await db.Songs.ToListAsync(), s => Assert.Equal(LibraryBuildStatus.Done, s.LibraryBuildStatus));
        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, first), $"{Album}/Intro.mp3");
        AssertBuilt(files, await Reload(db, second), $"{Album}/2-01 - Intro.mp3");
        AssertBuilt(files, await Reload(db, song), $"{Album}/Song.mp3");
        Assert.Equal(3, files.Directory.GetFiles(Album, "*.mp3").Length);
        // The track that kept its number is not queued again.
        Assert.Equal(0, await SweepAsync(db, TrackFileNameFormat.TitleOnly));

        Assert.Equal(2, await SweepAsync(db, TrackFileNameFormat.Numbered));
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        AssertBuilt(files, await Reload(db, song), $"{Album}/1-02 - Song.mp3");
        Assert.Equal(3, files.Directory.GetFiles(Album, "*.mp3").Length);
    }

    [Fact]
    public async Task ChangingTheFormatBack_BeforeTheRebuild_LeavesTheFilesWhereTheyWere()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);

        Assert.Equal(1, await SweepAsync(db, TrackFileNameFormat.TitleOnly));
        Assert.Equal(0, await SweepAsync(db, TrackFileNameFormat.Numbered));
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);

        AssertBuilt(files, await Reload(db, song), $"{Album}/1-02 - Song.mp3");
        Assert.Single(files.Directory.GetFiles(Album, "*.mp3"));
        Assert.Null((await Reload(db, song)).PreviousDestinationPath);
    }

    [PostgresFact]
    public async Task TitleOnly_FindsTheTakenName_OnPostgres()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using var db = pg.NewContext();
        var files = new MockFileSystem();
        var built = Add(db, files, Song("built", "ÉTÉ", track: 7));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        var later = Add(db, files, Song("later", "ÉTÉ", track: 1));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, built), $"{Album}/ÉTÉ.mp3");
        AssertBuilt(files, await Reload(db, later), $"{Album}/1-01 - ÉTÉ.mp3");
    }

    private static SongMetadata Song(string file, string title, int track, int disc = 1)
    {
        var song = LibraryBuilderServiceTests.CreateMatchedSong($"/source/{file}.mp3", file.Length, title, trackNumber: track);
        song.DiscNumber = disc;
        song.TotalDiscs = 2;
        song.LyricsStatus = LyricsStatus.Fetched;
        return song;
    }

    // Each source file holds its own name, so a test can tell whose audio is at a path.
    private static SongMetadata Add(MusicHoarderDbContext db, MockFileSystem files, SongMetadata song)
    {
        files.AddFile(song.SourcePath, new MockFileData(Path.GetFileNameWithoutExtension(song.SourcePath)));
        db.Songs.Add(song);
        return song;
    }

    private static Task<LibraryBuildBatchResult> BuildAsync(
        MusicHoarderDbContext db, MockFileSystem files, TrackFileNameFormat format = TrackFileNameFormat.TitleOnly, int batchSize = 100)
        => LibraryBuilderServiceTests
            .CreateService(db, files, new LibraryBuilderServiceTests.RecordingTagWriter(), batchSize: batchSize, fileNameFormat: format)
            .ProcessNextBatchAsync(Guid.NewGuid());

    private static Task<int> SweepAsync(MusicHoarderDbContext db, TrackFileNameFormat format)
        => new TrackFileRenameSweep(db, new DestinationPathResolver(Options()), Options()).QueueAsync(format, CancellationToken.None);

    private static Task<SongMetadata> Reload(MusicHoarderDbContext db, SongMetadata song)
        => db.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == song.Id);

    private static void AssertBuilt(MockFileSystem files, SongMetadata song, string path)
    {
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.False(song.IsDuplicate);
        Assert.Equal(path, song.DestinationPath);
        Assert.Equal(Path.GetFileNameWithoutExtension(song.SourcePath), files.File.ReadAllText(path));
    }

    private static Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> Options()
        => Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });

    private static MusicHoarderDbContext NewContext()
        => new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
