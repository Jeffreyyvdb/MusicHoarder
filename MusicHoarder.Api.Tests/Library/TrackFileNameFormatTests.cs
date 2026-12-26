using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task TitleOnly_DoesNotOverwriteAnotherTracksOnlyCopy_WithANumberedName()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var first = Add(db, files, Song("first", "Intro", track: 1));
        var second = Add(db, files, Song("second", "Intro", track: 2));
        var released = AddReleased(db, files, Song("released", "1-02 - Intro", track: 3), $"{Album}/1-02 - Intro.mp3");
        await db.SaveChangesAsync();

        // The released track is not in this batch.
        await BuildAsync(db, files, batchSize: 2);

        AssertBuilt(files, first, $"{Album}/Intro.mp3");
        AssertBuilt(files, second, $"{Album}/1-02 - Intro (2).mp3");
        Assert.Equal("released", files.File.ReadAllText(released.PreviousDestinationPath!));

        // Rebuilding a track with a counter in its name leaves the name alone.
        second.RequeueForRetag();
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        AssertBuilt(files, await Reload(db, second), $"{Album}/1-02 - Intro (2).mp3");
        AssertBuilt(files, await Reload(db, released), $"{Album}/1-02 - Intro.mp3");
    }

    [Fact]
    public async Task Numbered_DoesNotOverwriteAnotherTracksOnlyCopy()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Intro", track: 2));
        AddReleased(db, files, Song("released", "Outro", track: 3), $"{Album}/1-02 - Intro.mp3");
        await db.SaveChangesAsync();

        await BuildAsync(db, files, TrackFileNameFormat.Numbered, batchSize: 1);

        Assert.Equal(LibraryBuildStatus.Failed, (await Reload(db, song)).LibraryBuildStatus);
        Assert.Equal("released", files.File.ReadAllText($"{Album}/1-02 - Intro.mp3"));
    }

    [Fact]
    public async Task TitleOnly_NamesDifferByMoreThanCase_WhenATitleLooksLikeANumberedName()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        Add(db, files, Song("first", "Intro", track: 1));
        Add(db, files, Song("second", "Intro", track: 2));
        Add(db, files, Song("literal", "1-02 - INTRO", track: 3));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        Assert.Equal(3, files.Directory.GetFiles(Album, "*.mp3").Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData(false, "1-01 - Intro.mp3", "Intro.mp3")]
    [InlineData(true, "Intro.mp3", "Intro (2).mp3")]
    public async Task TitleOnly_KeepsATrackWithoutANumber_ThatSharesATitle(bool numberedFirst, string numberedName, string unnumberedName)
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var numbered = Add(db, files, Song("numbered", "Intro", track: 1));
        await db.SaveChangesAsync();
        if (numberedFirst)
            await BuildAsync(db, files);
        var unnumbered = Song("unnumbered-and-larger", "Intro", track: 0, disc: 2);
        unnumbered.TrackNumber = null;
        Add(db, files, unnumbered);
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, numbered), $"{Album}/{numberedName}");
        AssertBuilt(files, await Reload(db, unnumbered), $"{Album}/{unnumberedName}");
    }

    [Fact]
    public async Task ChangingTheFormat_RenamesTheFiles_AndKeepsWhatIsInThem()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var first = Add(db, files, Song("disc1", "Intro", track: 1, disc: 1));
        var second = Add(db, files, Song("disc2", "Intro", track: 1, disc: 2));
        var song = Add(db, files, Song("song", "Song", track: 2, disc: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        Assert.Equal(0, await RenameAsync(db, files, TrackFileNameFormat.Numbered));
        // Tags edited in the library: the one that is renamed and the one that keeps its name.
        files.File.WriteAllText($"{Album}/1-02 - Song.mp3", "edited song");
        files.File.WriteAllText($"{Album}/2-01 - Intro.mp3", "edited intro");

        Assert.Equal(2, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));

        await AssertLibraryAsync(db, files,
            (first, "Intro.mp3", "disc1"), (second, "2-01 - Intro.mp3", "edited intro"), (song, "Song.mp3", "edited song"));
        Assert.Equal(0, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));

        Assert.Equal(2, await RenameAsync(db, files, TrackFileNameFormat.Numbered));
        await AssertLibraryAsync(db, files,
            (first, "1-01 - Intro.mp3", "disc1"), (second, "2-01 - Intro.mp3", "edited intro"), (song, "1-02 - Song.mp3", "edited song"));
    }

    [Fact]
    public async Task ChangingTheFormat_RenamesATrackOnceItsNewNameIsFree_AndDropsCounters()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var literal = Add(db, files, Song("literal", "1-01 - Intro", track: 3));
        var other = Add(db, files, Song("other", "Intro", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        var first = Add(db, files, Song("first", "Intro", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        AssertBuilt(files, await Reload(db, first), $"{Album}/1-01 - Intro (2).mp3");

        Assert.Equal(3, await RenameAsync(db, files, TrackFileNameFormat.Numbered));

        await AssertLibraryAsync(db, files,
            (first, "1-01 - Intro.mp3", "first"), (other, "1-02 - Intro.mp3", "other"), (literal, "1-03 - 1-01 - Intro.mp3", "literal"));
    }

    [Fact]
    public async Task ChangingTheFormat_LeavesAFileItDoesNotKnow()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));

        Assert.Equal(0, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));

        AssertBuilt(files, await Reload(db, song), $"{Album}/1-01 - Song.mp3");
        Assert.Equal("unknown", files.File.ReadAllText($"{Album}/Song.mp3"));
    }

    [Fact]
    public async Task ARenameThatStoppedBeforeItWasSaved_IsFinishedBeforeABuildCanTakeTheName()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = AddReleasedBuilt(db, files, Song("released", "Intro", track: 1), $"{Album}/1-01 - Intro.mp3");
        song.PlanLibraryFileMove($"{Album}/Intro.mp3");
        files.File.Move($"{Album}/1-01 - Intro.mp3", $"{Album}/Intro.mp3");
        var other = Add(db, files, Song("other", "Intro", track: 2));
        await db.SaveChangesAsync();

        await Renamer(db, files).RecoverAsync(CancellationToken.None);
        await BuildAsync(db, files);

        await AssertLibraryAsync(db, files, (song, "Intro.mp3", "released"), (other, "1-02 - Intro.mp3", "other"));
    }

    [Fact]
    public async Task ABuild_NeverTakesTheNameAReleasedFileWasMovedTo()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = AddReleasedBuilt(db, files, Song("released", "Intro", track: 1), $"{Album}/1-01 - Intro.mp3");
        song.PlanLibraryFileMove($"{Album}/Intro.mp3");
        files.File.Move($"{Album}/1-01 - Intro.mp3", $"{Album}/Intro.mp3");
        Add(db, files, Song("other", "Intro", track: 2));
        await db.SaveChangesAsync();

        Assert.Equal(1, (await BuildAsync(db, files)).Failed);

        Assert.Equal("released", files.File.ReadAllText($"{Album}/Intro.mp3"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenameThatNeverMovedTheFile_IsForgotten(bool nameTaken)
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = AddReleasedBuilt(db, files, Song("released", "Intro", track: 1), $"{Album}/1-01 - Intro.mp3");
        song.PlanLibraryFileMove($"{Album}/Intro.mp3");
        if (nameTaken)
            files.AddFile($"{Album}/Intro.mp3", new MockFileData("unknown"));
        await db.SaveChangesAsync();

        await Renamer(db, files).RecoverAsync(CancellationToken.None);

        var row = await Reload(db, song);
        Assert.Equal(($"{Album}/1-01 - Intro.mp3", null), (row.DestinationPath, row.RenamedToPath));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestThatWritesTheOldPathBack_DoesNotLoseTheOnlyCopy(bool reset)
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await using var db = pg.NewContext();
        var files = new MockFileSystem();
        var song = AddReleasedBuilt(db, files, Song("released", "Intro", track: 1), $"{Album}/1-01 - Intro.mp3");
        await db.SaveChangesAsync();
        await using var request = pg.NewContext();
        var read = await request.Songs.IgnoreQueryFilters().SingleAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));
        if (reset)
            read.ResetLibraryBuild();
        else
            read.RequeueForRetag();
        await request.SaveChangesAsync();
        Assert.Equal($"{Album}/1-01 - Intro.mp3", (await Reload(db, song)).PreviousDestinationPath);

        await Renamer(db, files).RecoverAsync(CancellationToken.None);
        await BuildAsync(db, files);

        await AssertLibraryAsync(db, files, (song, "Intro.mp3", "released"));
    }

    [Fact]
    public async Task ChangingTheFormat_DoesNotTakeAFileItDoesNotKnow_WhenItsOwnIsGone()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        song.MarkBuildDone($"{Album}/1-01 - Song.mp3");
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));
        await db.SaveChangesAsync();

        Assert.Equal(0, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));

        Assert.Equal($"{Album}/1-01 - Song.mp3", (await Reload(db, song)).DestinationPath);
    }

    [Fact]
    public async Task ARebuild_KeepsTheFormatOfTheFile_SoAnUnknownFileUnderTheNewNameStays()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));
        song.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, song), $"{Album}/1-01 - Song.mp3");
        Assert.Equal("unknown", files.File.ReadAllText($"{Album}/Song.mp3"));
    }

    [Fact]
    public async Task ARebuild_AfterARetitle_KeepsTheFormatOfTheFile()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var numbered = Add(db, files, Song("numbered", "Old", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        var plain = Add(db, files, Song("plain", "Older", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        numbered.Title = "New";
        plain.Title = "Newer";
        numbered.RequeueForRetag();
        plain.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        await AssertLibraryAsync(db, files, (numbered, "1-01 - New.mp3", "numbered"), (plain, "Newer.mp3", "plain"));
    }

    [Fact]
    public async Task TitleOnly_DoesNotDeleteAnUnknownNumberedFile_BesideANewOne()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        files.AddFile($"{Album}/01 - Song.mp3", new MockFileData("unknown"));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, song), $"{Album}/Song.mp3");
        Assert.Equal("unknown", files.File.ReadAllText($"{Album}/01 - Song.mp3"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Numbered_KeepsATrackWhoseTitleReadsLikeAnotherTracksNumberedName(bool otherIsNew)
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var other = Song("much-larger", "Intro", track: 1);
        if (!otherIsNew)
            Add(db, files, other);
        var literal = Add(db, files, Song("small", "1-01 - Intro", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        files.File.Delete(literal.SourcePath);
        literal.MarkSourceReleased();
        if (otherIsNew)
            Add(db, files, other);
        else
            other.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files, TrackFileNameFormat.Numbered);

        AssertBuilt(files, await Reload(db, literal), $"{Album}/1-01 - Intro.mp3");
    }

    [Theory]
    [InlineData(TrackFileNameFormat.TitleOnly)]
    [InlineData(TrackFileNameFormat.Numbered)]
    public async Task ATitleThatChangesOnlyInCase_KeepsItsFile_OnAShareThatIgnoresCase(TrackFileNameFormat format)
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "INTRO", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, format);
        var old = song.DestinationPath!;
        song.Title = "Intro";
        song.RequeueForRetag();
        await db.SaveChangesAsync();

        await LibraryBuilderServiceTests
            .CreateService(db, new IgnoringCase(files, old), new LibraryBuilderServiceTests.RecordingTagWriter(), fileNameFormat: format)
            .ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(old.Replace("INTRO", "Intro"), (await Reload(db, song)).DestinationPath);
        Assert.Equal("song", files.File.ReadAllText(old));
    }

    [Fact]
    public async Task ATitleThatChangesOnlyInCase_LeavesOneFile_WhereCaseCounts()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "INTRO", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        song.Title = "Intro";
        song.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        await AssertLibraryAsync(db, files, (song, "Intro.mp3", "song"));
    }

    [Fact]
    public async Task TitleOnly_KeepsATrackWhoseTitleReadsLikeATempFile()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Intro", track: 1));
        await db.SaveChangesAsync();
        var odd = Add(db, files, Song("odd", $"Intro.tmp.{song.Id}.77", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        song.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, odd), $"{Album}/Intro.tmp.{song.Id}.77.mp3");
    }

    [Fact]
    public async Task ChangingTheFormat_LeavesAFileAnotherLibraryPlays_UnderAnotherSpelling()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Intro", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        var player = Song("player", "Other", track: 2);
        player.OwnerUserId = Guid.NewGuid();
        player.SourcePath = song.DestinationPath!.Replace("Artist", "ARTIST");
        db.Songs.Add(player);
        await db.SaveChangesAsync();

        Assert.Equal(0, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));
    }

    [Fact]
    public async Task ChangingTheFormat_RenamesACopyBuiltUnderAnotherSpellingOfItsTitle()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        Add(db, files, Song("small", "INTRO", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        var larger = Add(db, files, Song("much-larger", "Intro", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        AssertBuilt(files, await Reload(db, larger), $"{Album}/INTRO.mp3");

        Assert.Equal(1, await RenameAsync(db, files, TrackFileNameFormat.Numbered));

        await AssertLibraryAsync(db, files, (larger, "1-01 - Intro.mp3", "much-larger"));
    }

    [Fact]
    public async Task ChangingTheFormat_LeavesASongThatIsResetMeanwhile()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using var db = new MusicHoarderDbContext(options);
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        db.ChangeTracker.Clear();

        var resolver = new BeforeResolving(new DestinationPathResolver(Options()), () =>
        {
            using var elsewhere = new MusicHoarderDbContext(options);
            elsewhere.Songs.IgnoreQueryFilters().Single(s => s.Id == song.Id).ResetLibraryBuild();
            elsewhere.SaveChanges();
        });
        Assert.Equal(0, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly, resolver));

        Assert.Equal($"{Album}/1-01 - Song.mp3", (await Reload(db, song)).PreviousDestinationPath);
        Assert.True(files.File.Exists($"{Album}/1-01 - Song.mp3"));
    }

    [Fact]
    public async Task ChangingTheFormat_MovesTheStoredFileRecordAlong_ButNotAFileAnotherSongPlays()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var stored = Add(db, files, Song("stored", "Stored", track: 1));
        var shared = Add(db, files, Song("shared", "Shared", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, TrackFileNameFormat.Numbered);
        var asset = new AudioAsset { Sha256 = new string('a', 64), StoragePath = $"{Album}/1-01 - Stored.mp3", SizeBytes = 1, Container = "mp3" };
        db.AudioAssets.Add(asset);
        var player = Song("player", "Shared", track: 2);
        player.OwnerUserId = Guid.NewGuid();
        player.SourcePath = $"{Album}/1-02 - Shared.mp3";
        db.Songs.Add(player);
        await db.SaveChangesAsync();

        Assert.Equal(1, await RenameAsync(db, files, TrackFileNameFormat.TitleOnly));

        AssertBuilt(files, await Reload(db, stored), $"{Album}/Stored.mp3");
        Assert.Equal($"{Album}/Stored.mp3", (await db.AudioAssets.SingleAsync()).StoragePath);
        AssertBuilt(files, await Reload(db, shared), $"{Album}/1-02 - Shared.mp3");
    }

    [Theory]
    [InlineData("Intro", "ARTIST/2026 - ALBUM/Intro.mp3")]
    [InlineData("intro", "Artist/2026 - Album/INTRO.mp3")]
    public async Task TitleOnly_SeesATakenName_WhenTheFolderOrTitleDiffersInCase(string title, string takenPath)
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var fresh = Add(db, files, Song("fresh", title, track: 1));
        AddReleased(db, files, Song("released", "Intro", track: 2), $"/dest/{takenPath}");
        await db.SaveChangesAsync();

        await BuildAsync(db, files, batchSize: 1);

        AssertBuilt(files, await Reload(db, fresh), $"{Album}/1-01 - {title}.mp3");
    }

    [Fact]
    public async Task TitleOnly_RetiresALaterCopy_WhoseTitleDiffersInCase()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var first = Song("existing-copy", "INTRO", track: 0);
        first.TrackNumber = null;
        Add(db, files, first);
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        var later = Song("later", "Intro", track: 0);
        later.TrackNumber = null;
        Add(db, files, later);
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        Assert.Equal(first.Id, (await Reload(db, later)).DuplicateOfId);
        AssertBuilt(files, await Reload(db, first), $"{Album}/INTRO.mp3");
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

        db.ChangeTracker.Clear();
        Assert.Equal(1, await RenameAsync(db, files, TrackFileNameFormat.Numbered));
        AssertBuilt(files, await Reload(db, built), $"{Album}/1-07 - ÉTÉ.mp3");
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

    // Reset for a rebuild after its source was deleted: the library file is the only copy of its audio.
    private static SongMetadata AddReleased(MusicHoarderDbContext db, MockFileSystem files, SongMetadata song, string path)
    {
        song.MarkBuildDone(path);
        song.MarkSourceReleased();
        song.ResetLibraryBuild();
        files.AddFile(path, new MockFileData(Path.GetFileNameWithoutExtension(song.SourcePath)));
        db.Songs.Add(song);
        return song;
    }

    // Built, and its source deleted since: the library file is the only copy of its audio.
    private static SongMetadata AddReleasedBuilt(MusicHoarderDbContext db, MockFileSystem files, SongMetadata song, string path)
    {
        song.MarkBuildDone(path);
        song.MarkSourceReleased();
        files.AddFile(path, new MockFileData(Path.GetFileNameWithoutExtension(song.SourcePath)));
        db.Songs.Add(song);
        return song;
    }

    // Every spelling of one path is one file, as on a share that ignores case.
    private sealed class IgnoringCase(MockFileSystem files, string path) : DelegatingFileSystem(files, new OneFile(files, path));

    private sealed class OneFile(MockFileSystem files, string path) : MockFile(files)
    {
        public override bool Exists(string? asked) => base.Exists(Real(asked!));

        public override void Move(string from, string to, bool overwrite) => base.Move(from, Real(to), overwrite);

        private string Real(string asked) => string.Equals(asked, path, StringComparison.OrdinalIgnoreCase) ? path : asked;
    }

    private static Task<LibraryBuildBatchResult> BuildAsync(
        MusicHoarderDbContext db, MockFileSystem files, TrackFileNameFormat format = TrackFileNameFormat.TitleOnly, int batchSize = 100)
        => LibraryBuilderServiceTests
            .CreateService(db, files, new LibraryBuilderServiceTests.RecordingTagWriter(), batchSize: batchSize, fileNameFormat: format)
            .ProcessNextBatchAsync(Guid.NewGuid());

    private static Task<int> RenameAsync(
        MusicHoarderDbContext db, MockFileSystem files, TrackFileNameFormat format, IDestinationPathResolver? resolver = null)
        => Renamer(db, files, resolver).RenameAsync(format, CancellationToken.None);

    private static TrackFileRenamer Renamer(MusicHoarderDbContext db, MockFileSystem files, IDestinationPathResolver? resolver = null)
        => new(db, resolver ?? new DestinationPathResolver(Options()), files, Options(), NullLogger<TrackFileRenamer>.Instance);

    private static async Task AssertLibraryAsync(
        MusicHoarderDbContext db, MockFileSystem files, params (SongMetadata Song, string Name, string Content)[] expected)
    {
        foreach (var (song, name, content) in expected)
        {
            var row = await Reload(db, song);
            Assert.Equal((LibraryBuildStatus.Done, $"{Album}/{name}", null), (row.LibraryBuildStatus, row.DestinationPath, row.PreviousDestinationPath));
            Assert.Equal(content, files.File.ReadAllText(row.DestinationPath!));
        }
        Assert.Equal(expected.Length, files.Directory.GetFiles(Album, "*.mp3").Length);
    }

    private sealed class BeforeResolving(IDestinationPathResolver inner, Action once) : IDestinationPathResolver
    {
        private Action? _once = once;

        public string ResolvePath(SongMetadata song) => inner.ResolvePath(song);

        public string ResolveFileName(SongMetadata song, TrackFileNameFormat format)
        {
            Interlocked.Exchange(ref _once, null)?.Invoke();
            return inner.ResolveFileName(song, format);
        }
    }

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
