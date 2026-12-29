using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryPathTemplateTests
{
    private static readonly LibraryPathTemplate Numbered = LibraryPathTemplate.Default;
    private static readonly LibraryPathTemplate TitleOnly = LibraryPathTemplate.Parse("{albumartist}/[{year} - ]{album}/{title}");

    private const string Album = "/dest/Artist/2026 - Album";

    [Theory]
    [InlineData(null, "Artist/2026 - Album/2-03 - Song.mp3")]
    [InlineData("  ", "Artist/2026 - Album/2-03 - Song.mp3")]
    [InlineData("{albumartist}/{album}[ ({year})]/{track} {title}", null)]
    [InlineData("{albumartist}/{album}[ ({year})]/[{track} ]{title}", "Artist/Album (2026)/03 Song.mp3")]
    [InlineData("{AlbumArtist} - {album}/[{track:000}. ]{artist} - {title}", "Artist - Album/003. Artist - Song.mp3")]
    [InlineData("Music/{albumartist}/{album} \\[FLAC\\]/[Disc {disc} Track {track:0} ]{title}", "Music/Artist/Album [FLAC]/Disc 2 Track 3 Song.mp3")]
    public void ATemplate_WritesThePath(string? source, string? expected)
    {
        Assert.Equal(expected is not null, LibraryPathTemplate.TryParse(source, out var template, out _));
        if (expected is not null)
            Assert.Equal($"/dest/{expected}", new DestinationPathResolver(Options()).ResolvePath(Song("a", "Song", track: 3, disc: 2), null, template!));
    }

    [Theory]
    [InlineData("[{year} - ]", "", "Album")]
    [InlineData("", "[[{disc}-]{track} - ]", "Song")]
    public void AnOptionalPart_IsLeftOut_WhenItsValueIsMissing(string folder, string file, string bare)
    {
        var song = Song("a", "Song", track: 0);
        (song.Year, song.TrackNumber) = (null, null);
        var template = LibraryPathTemplate.Parse($"{{albumartist}}/{folder}{{album}}/{file}{{title}}");

        var path = new DestinationPathResolver(Options()).ResolvePath(song, null, template);

        Assert.Equal("/dest/Artist/Album/Song.mp3", path);
        Assert.Contains(bare, path);
    }

    [Theory]
    [InlineData("{title}", "The folders need {albumartist}")]
    [InlineData("{albumartist}/{title}", "The folders need {album}")]
    [InlineData("{albumartist}/[{album}]/{title}", "The folders need {album}")]
    [InlineData("{albumartist}/{album}/[{track}]", "The file name needs {title}")]
    [InlineData("{albumartist}/{album}/{track} - {title}", "Not every track has a track number")]
    [InlineData("{albumartist}/{album}/[Disc {disc}]/{title}", "{disc} can only be in the file name")]
    [InlineData("{artist}/{album}/{title}", "{artist} can only be in the file name")]
    [InlineData("{albumartist}/{album}/{name}", "{name} is not known")]
    [InlineData("{albumartist}/{album}/{title", "never closed with a }")]
    [InlineData("{albumartist}/{album}/[{track} {title}", "never closed with a ]")]
    [InlineData("{albumartist}/{album}/{track}] {title}", "] without a [")]
    [InlineData("{albumartist}/{album}/[live] {title}", "needs a value")]
    [InlineData("{albumartist}/{album}/{title:00}", "Digits are written as zeros")]
    [InlineData("{albumartist}//{album}/{title}", "is empty")]
    [InlineData("/{albumartist}/{album}/{title}", "is empty")]
    [InlineData("{albumartist}/../{album}/{title}", "only dots or spaces")]
    [InlineData("{albumartist}/{album}/{title}?", "“?” cannot be used")]
    [InlineData("{albumartist}/{album}/......................................................................................................{title}", "too much fixed text")]
    public void ABrokenTemplate_SaysWhatIsWrong(string source, string problem)
    {
        Assert.False(LibraryPathTemplate.TryParse(source, out _, out var error));
        Assert.Contains(problem, error);
    }

    [Fact]
    public void ALongName_IsCutBetweenCharacters_AndKeepsItsExtension()
    {
        var song = Song("a", "Song", track: 1);
        song.Album = string.Concat(Enumerable.Repeat("🎵", 100));

        var path = new DestinationPathResolver(Options()).ResolvePath(song, null, TitleOnly);

        var folder = Path.GetFileName(Path.GetDirectoryName(path))!;
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(folder) <= 200);
        Assert.DoesNotContain('\uFFFD', folder);
        Assert.EndsWith("/Song.mp3", path);
    }

    [Fact]
    public async Task ChangingTheFolders_MovesAnAlbumWithItsCover_AndRemovesTheOldFolders()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var first = Add(db, files, Song("first", "One", track: 1));
        var second = Add(db, files, Song("second", "Two", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        files.AddFile($"{Album}/cover.jpg", new MockFileData("cover"));
        var template = LibraryPathTemplate.Parse("Music/{albumartist}/{album}[ ({year})]/{title}");

        Assert.Equal(2, await MoveAsync(db, files, template));

        AssertBuilt(files, await Reload(db, first), "/dest/Music/Artist/Album (2026)/One.mp3");
        AssertBuilt(files, await Reload(db, second), "/dest/Music/Artist/Album (2026)/Two.mp3");
        Assert.Equal("cover", files.File.ReadAllText("/dest/Music/Artist/Album (2026)/cover.jpg"));
        Assert.False(files.Directory.Exists("/dest/Artist"));
    }

    [Fact]
    public async Task ChangingTheFolders_LeavesAFolderThatHoldsAnotherFile()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        Add(db, files, Song("first", "One", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        files.AddFile($"{Album}/booklet.pdf", new MockFileData("booklet"));

        Assert.Equal(1, await MoveAsync(db, files, LibraryPathTemplate.Parse("{albumartist}/{album}/{title}")));

        Assert.Equal("booklet", files.File.ReadAllText($"{Album}/booklet.pdf"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FoldersWithoutAYear_KeepBothAlbumsOfOneName(bool built)
    {
        // With the election on, albums of one artist and name are one album with one year.
        await using var db = NewContext();
        var files = new MockFileSystem();
        var template = LibraryPathTemplate.Parse("{albumartist}/{album}/[{track} - ]{title}");
        var old = Add(db, files, Song("old", "Intro", track: 1));
        var later = Song("much-larger", "Intro", track: 1);
        later.Year = 2030;
        Add(db, files, later);
        await db.SaveChangesAsync();

        if (built)
        {
            await BuildAsync(db, files, Numbered, electAlbums: false);
            Assert.Equal(2, await MoveAsync(db, files, template, electAlbums: false));
        }
        else
        {
            await BuildAsync(db, files, template, electAlbums: false);
        }

        var rows = new[] { await Reload(db, old), await Reload(db, later) };
        Assert.All(rows, r => AssertBuilt(files, r, r.DestinationPath!));
        Assert.Equal(["/dest/Artist/Album/01 - Intro (2).mp3", "/dest/Artist/Album/01 - Intro.mp3"],
            rows.Select(r => r.DestinationPath!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Preview_SaysWhatAMoveThenDoes()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var songs = new[]
        {
            Add(db, files, Song("one", "Intro", track: 1)),
            Add(db, files, Song("two", "Intro", track: 2)),
            Add(db, files, Song("three", "Song", track: 3)),
        };
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);

        var preview = await Mover(db, files).PreviewAsync(TitleOnly, CancellationToken.None);
        Assert.Equal((2, 0, 2), (preview.Files, preview.Separated, preview.Examples.Count));
        Assert.True(files.File.Exists($"{Album}/1-01 - Intro.mp3"));

        Assert.Equal(preview.Files, await MoveAsync(db, files, TitleOnly));
        foreach (var example in preview.Examples)
        {
            Assert.False(files.File.Exists($"/dest/{example.From}"));
            Assert.True(files.File.Exists($"/dest/{example.To}"));
        }
        Assert.All(songs, s => Assert.Equal(TitleOnly.Source, Reload(db, s).Result.LibraryPathTemplate));
        Assert.Equal(0, (await Mover(db, files).PreviewAsync(TitleOnly, CancellationToken.None)).Files);
    }

    [Fact]
    public async Task ALibraryFromBeforeTemplates_IsLeftAlone_OnTheDefault()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        song.MarkBuildDone($"{Album}/an older name.mp3");
        files.AddFile($"{Album}/an older name.mp3", new MockFileData("song"));
        await db.SaveChangesAsync();

        Assert.False(await Mover(db, files).HasWorkAsync(Numbered, CancellationToken.None));
        Assert.Equal(0, await MoveAsync(db, files, Numbered));
    }

    [Fact]
    public void TheDefault_KeepsASpaceThatARemovedCharacterLeaves()
        => Assert.Equal($"{Album}/1-01 - Song .mp3", new DestinationPathResolver(Options()).ResolvePath(Song("a", "Song ?", track: 1)));

    [Theory]
    [InlineData("{albumartist}{album}/{title}")]
    [InlineData("[{year}{albumartist}]/{albumartist}{album}/{title}")]
    public async Task ArtistAndAlbumInOneName_KeepTheTracksOfTwoAlbums(string source)
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var template = LibraryPathTemplate.Parse(source);
        SongMetadata Of(string artist, string album)
        {
            var song = Song(artist, "Intro", track: 1);
            (song.Artist, song.AlbumArtist, song.Album, song.Year) = (artist, artist, album, null);
            return Add(db, files, song);
        }
        var first = Of("A", "BC");
        await db.SaveChangesAsync();
        await BuildAsync(db, files, template);
        var second = Of("AB", "C");
        await db.SaveChangesAsync();

        await BuildAsync(db, files, template);

        AssertBuilt(files, await Reload(db, first), "/dest/ABC/Intro.mp3");
        AssertBuilt(files, await Reload(db, second), "/dest/ABC/1-01 - Intro.mp3");
    }

    [Fact]
    public async Task ChangingOnlyTheCaseOfAFolder_MovesTheFiles_WhereCaseCounts()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, LibraryPathTemplate.Parse("music/{albumartist}/{album}/{title}"));

        Assert.Equal(1, await MoveAsync(db, files, LibraryPathTemplate.Parse("Music/{albumartist}/{album}/{title}")));

        AssertBuilt(files, await Reload(db, song), "/dest/Music/Artist/Album/Song.mp3");
    }

    [Fact]
    public async Task Preview_KnowsAboutAnUnknownFileInTheWay()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));

        Assert.Equal(0, (await Mover(db, files).PreviewAsync(TitleOnly, CancellationToken.None)).Files);
        var elsewhere = LibraryPathTemplate.Parse("{albumartist}/{album}/{title}");
        files.AddFile("/dest/Artist/Album/Song.mp3", new MockFileData("unknown"));
        var preview = await Mover(db, files).PreviewAsync(elsewhere, CancellationToken.None);
        Assert.Equal([new LibraryMoveExample("Artist/2026 - Album/1-01 - Song.mp3", "Artist/Album/1-01 - Song.mp3")], preview.Examples);
        Assert.Equal(1, await MoveAsync(db, files, elsewhere));
        Assert.Equal("song", files.File.ReadAllText("/dest/Artist/Album/1-01 - Song.mp3"));
    }

    [Fact]
    public async Task Recovery_DoesNotTakeAnUnknownFile_AtThePathASavedMoveLeft()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = AddReleasedBuilt(db, files, Song("released", "Intro", track: 1), $"{Album}/1-01 - Intro.mp3");
        await db.SaveChangesAsync();
        Assert.Equal(1, await MoveAsync(db, files, TitleOnly));
        // A request that read the song before the move writes the old path back.
        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        row.DestinationPath = $"{Album}/1-01 - Intro.mp3";
        row.ResetLibraryBuild();
        files.AddFile($"{Album}/1-01 - Intro.mp3", new MockFileData("unknown"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Mover(db, files).RecoverAsync(CancellationToken.None);
        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, song), $"{Album}/Intro.mp3");
    }

    [Fact]
    public void ANameOfOnlyDots_KeepsItsPlaceInThePath()
    {
        var song = Song("a", "... ?", track: 1);
        song.Album = "... ?";

        Assert.Equal("/dest/Artist/_/_.mp3", new DestinationPathResolver(Options()).ResolvePath(
            song, null, LibraryPathTemplate.Parse("{albumartist}/{album}/{title}")));
    }

    [Fact]
    public async Task ABuild_ReadsTheMovedFile_WhenAStaleResetComesAfterRecovery()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = AddReleasedBuilt(db, files, Song("released", "Intro", track: 1), $"{Album}/1-01 - Intro.mp3");
        await db.SaveChangesAsync();
        Assert.Equal(1, await MoveAsync(db, files, TitleOnly));
        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        row.DestinationPath = $"{Album}/1-01 - Intro.mp3";
        row.ResetLibraryBuild();
        AddReleasedBuilt(db, files, Song("second", "1-01 - Intro", track: 2), $"{Album}/1-01 - Intro.mp3");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await BuildAsync(db, files);

        var built = await Reload(db, song);
        AssertBuilt(files, built, built.DestinationPath!);
        Assert.Equal("second", files.File.ReadAllText($"{Album}/1-01 - Intro.mp3"));
    }

    [Fact]
    public async Task ATitleThatChangesOnlyInCase_DoesNotOverwriteAnUnknownFile_WhereCaseCounts()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = AddReleased(db, files, Song("released", "Intro", track: 1), $"{Album}/intro.mp3");
        files.AddFile($"{Album}/Intro.mp3", new MockFileData("unknown"));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, song), $"{Album}/1-01 - Intro.mp3");
        Assert.Equal("unknown", files.File.ReadAllText($"{Album}/Intro.mp3"));
    }

    [Fact]
    public async Task ArtistInTheName_KeepsTwoUnnumberedTracksOfOneTitle()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        SongMetadata By(string file, string artist)
        {
            var song = Song(file, "Freestyle", track: 0);
            (song.TrackNumber, song.Artist) = (null, artist);
            return Add(db, files, song);
        }
        var first = By("first", "Guest A");
        var second = By("second", "Guest B");
        await db.SaveChangesAsync();

        await BuildAsync(db, files, LibraryPathTemplate.Parse("{albumartist}/{album}/{artist} - {title}"));

        AssertBuilt(files, await Reload(db, first), "/dest/Artist/Album/Guest A - Freestyle.mp3");
        AssertBuilt(files, await Reload(db, second), "/dest/Artist/Album/Guest B - Freestyle.mp3");
    }

    [Fact]
    public async Task TheDefault_SeesANameThatAFileOfAnotherTemplateHas_InAnotherCase()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var fresh = Add(db, files, Song("fresh", "Intro", track: 1));
        var released = AddReleased(db, files, Song("released", "1-01 - INTRO", track: 2), $"{Album}/1-01 - INTRO.mp3");
        released.LibraryPathTemplate = TitleOnly.Source;
        await db.SaveChangesAsync();

        await BuildAsync(db, files, Numbered, batchSize: 1);

        AssertBuilt(files, await Reload(db, fresh), $"{Album}/1-01 - Intro (2).mp3");
    }

    [Fact]
    public async Task ABuild_SeesTheNameAFileWasMovedTo_InAnotherCase_WhenAStaleRequestWroteTheOldPathBack()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var released = AddReleasedBuilt(db, files, Song("released", "INTRO", track: 1), $"{Album}/1-01 - INTRO.mp3");
        await db.SaveChangesAsync();
        Assert.Equal(1, await MoveAsync(db, files, TitleOnly));
        (await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == released.Id)).DestinationPath = $"{Album}/1-01 - INTRO.mp3";
        var fresh = Add(db, files, Song("fresh", "Intro", track: 2));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, fresh), $"{Album}/1-02 - Intro.mp3");
    }

    [Fact]
    public async Task Preview_LeavesOutAFileThatTwoSongsPointAt()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        AddReleasedBuilt(db, files, Song("one", "Song", track: 1), $"{Album}/1-01 - Song.mp3");
        AddReleasedBuilt(db, files, Song("two", "Song", track: 1), $"{Album}/1-01 - Song.mp3").MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await Mover(db, files).PreviewAsync(TitleOnly, CancellationToken.None)).Files);
        Assert.Equal(0, await MoveAsync(db, files, TitleOnly));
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

        await BuildAsync(db, files, Numbered, batchSize: 1);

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
    public async Task ChangingTheTemplate_RenamesTheFiles_AndKeepsWhatIsInThem()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var first = Add(db, files, Song("disc1", "Intro", track: 1, disc: 1));
        var second = Add(db, files, Song("disc2", "Intro", track: 1, disc: 2));
        var song = Add(db, files, Song("song", "Song", track: 2, disc: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        Assert.Equal(0, await MoveAsync(db, files, Numbered));
        // Tags edited in the library: the one that is renamed and the one that keeps its name.
        files.File.WriteAllText($"{Album}/1-02 - Song.mp3", "edited song");
        files.File.WriteAllText($"{Album}/2-01 - Intro.mp3", "edited intro");

        Assert.Equal(2, await MoveAsync(db, files, TitleOnly));

        await AssertLibraryAsync(db, files,
            (first, "Intro.mp3", "disc1"), (second, "2-01 - Intro.mp3", "edited intro"), (song, "Song.mp3", "edited song"));
        Assert.Equal(0, await MoveAsync(db, files, TitleOnly));

        Assert.Equal(2, await MoveAsync(db, files, Numbered));
        await AssertLibraryAsync(db, files,
            (first, "1-01 - Intro.mp3", "disc1"), (second, "2-01 - Intro.mp3", "edited intro"), (song, "1-02 - Song.mp3", "edited song"));
    }

    [Fact]
    public async Task ChangingTheTemplate_RenamesATrackOnceItsNewNameIsFree_AndDropsCounters()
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

        Assert.Equal(3, await MoveAsync(db, files, Numbered));

        await AssertLibraryAsync(db, files,
            (first, "1-01 - Intro.mp3", "first"), (other, "1-02 - Intro.mp3", "other"), (literal, "1-03 - 1-01 - Intro.mp3", "literal"));
    }

    [Fact]
    public async Task ChangingTheTemplate_LeavesAFileItDoesNotKnow()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));

        Assert.Equal(0, await MoveAsync(db, files, TitleOnly));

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

        await Mover(db, files).RecoverAsync(CancellationToken.None);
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
        var other = Add(db, files, Song("other", "Intro", track: 2));
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        Assert.Equal("released", files.File.ReadAllText($"{Album}/Intro.mp3"));
        AssertBuilt(files, await Reload(db, other), $"{Album}/1-02 - Intro.mp3");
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

        await Mover(db, files).RecoverAsync(CancellationToken.None);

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
        Assert.Equal(1, await MoveAsync(db, files, TitleOnly));
        if (reset)
            read.ResetLibraryBuild();
        else
            read.RequeueForRetag();
        await request.SaveChangesAsync();
        Assert.Equal($"{Album}/1-01 - Intro.mp3", (await Reload(db, song)).PreviousDestinationPath);

        await Mover(db, files).RecoverAsync(CancellationToken.None);
        await BuildAsync(db, files);

        await AssertLibraryAsync(db, files, (song, "Intro.mp3", "released"));
    }

    [Fact]
    public async Task ChangingTheTemplate_DoesNotTakeAFileItDoesNotKnow_WhenItsOwnIsGone()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        song.MarkBuildDone($"{Album}/1-01 - Song.mp3");
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));
        await db.SaveChangesAsync();

        Assert.Equal(0, await MoveAsync(db, files, TitleOnly));

        Assert.Equal($"{Album}/1-01 - Song.mp3", (await Reload(db, song)).DestinationPath);
    }

    [Fact]
    public async Task ARebuild_GivesTheFileItsNewPath_ButLeavesAnUnknownFileThere()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        files.AddFile($"{Album}/Song.mp3", new MockFileData("unknown"));
        song.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        AssertBuilt(files, await Reload(db, song), $"{Album}/1-01 - Song.mp3");
        Assert.Equal("unknown", files.File.ReadAllText($"{Album}/Song.mp3"));
    }

    [Fact]
    public async Task ARebuild_AfterARetitle_UsesTheChosenTemplate()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var numbered = Add(db, files, Song("numbered", "Old", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        var plain = Add(db, files, Song("plain", "Older", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files);
        numbered.Title = "New";
        plain.Title = "Newer";
        numbered.RequeueForRetag();
        plain.RequeueForRetag();
        await db.SaveChangesAsync();

        await BuildAsync(db, files);

        await AssertLibraryAsync(db, files, (numbered, "New.mp3", "numbered"), (plain, "Newer.mp3", "plain"));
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

        await BuildAsync(db, files, Numbered);

        AssertBuilt(files, await Reload(db, literal), $"{Album}/1-01 - Intro.mp3");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATitleThatChangesOnlyInCase_KeepsItsFile_OnAShareThatIgnoresCase(bool numbered)
    {
        var format = numbered ? Numbered : TitleOnly;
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
            .CreateService(db, new IgnoringCase(files, old), new LibraryBuilderServiceTests.RecordingTagWriter(), pathTemplate: format)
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
    public async Task ChangingTheTemplate_LeavesAFileAnotherLibraryPlays_UnderAnotherSpelling()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Intro", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        var player = Song("player", "Other", track: 2);
        player.OwnerUserId = Guid.NewGuid();
        player.SourcePath = song.DestinationPath!.Replace("Artist", "ARTIST");
        db.Songs.Add(player);
        await db.SaveChangesAsync();

        Assert.Equal(0, await MoveAsync(db, files, TitleOnly));
    }

    [Fact]
    public async Task ChangingTheTemplate_RenamesACopyBuiltUnderAnotherSpellingOfItsTitle()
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

        Assert.Equal(1, await MoveAsync(db, files, Numbered));

        await AssertLibraryAsync(db, files, (larger, "1-01 - Intro.mp3", "much-larger"));
    }

    [Fact]
    public async Task ChangingTheTemplate_LeavesASongThatIsResetMeanwhile()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using var db = new MusicHoarderDbContext(options);
        var files = new MockFileSystem();
        var song = Add(db, files, Song("song", "Song", track: 1));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        db.ChangeTracker.Clear();

        var resolver = new BeforeResolving(new DestinationPathResolver(Options()), () =>
        {
            using var elsewhere = new MusicHoarderDbContext(options);
            elsewhere.Songs.IgnoreQueryFilters().Single(s => s.Id == song.Id).ResetLibraryBuild();
            elsewhere.SaveChanges();
        });
        Assert.Equal(0, await MoveAsync(db, files, TitleOnly, resolver));

        Assert.Equal($"{Album}/1-01 - Song.mp3", (await Reload(db, song)).PreviousDestinationPath);
        Assert.True(files.File.Exists($"{Album}/1-01 - Song.mp3"));
    }

    [Fact]
    public async Task ChangingTheTemplate_MovesTheStoredFileRecordAlong_ButNotAFileAnotherSongPlays()
    {
        await using var db = NewContext();
        var files = new MockFileSystem();
        var stored = Add(db, files, Song("stored", "Stored", track: 1));
        var shared = Add(db, files, Song("shared", "Shared", track: 2));
        await db.SaveChangesAsync();
        await BuildAsync(db, files, Numbered);
        var asset = new AudioAsset { Sha256 = new string('a', 64), StoragePath = $"{Album}/1-01 - Stored.mp3", SizeBytes = 1, Container = "mp3" };
        db.AudioAssets.Add(asset);
        var player = Song("player", "Shared", track: 2);
        player.OwnerUserId = Guid.NewGuid();
        player.SourcePath = $"{Album}/1-02 - Shared.mp3";
        db.Songs.Add(player);
        await db.SaveChangesAsync();

        Assert.Equal(1, await MoveAsync(db, files, TitleOnly));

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
        Assert.Equal(1, await MoveAsync(db, files, Numbered));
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
        MusicHoarderDbContext db, MockFileSystem files, LibraryPathTemplate? template = null, int batchSize = 100, bool electAlbums = true)
        => LibraryBuilderServiceTests
            .CreateService(db, files, new LibraryBuilderServiceTests.RecordingTagWriter(), batchSize: batchSize,
                enableAlbumIdentityReconciliation: electAlbums, pathTemplate: template ?? TitleOnly)
            .ProcessNextBatchAsync(Guid.NewGuid());

    private static Task<int> MoveAsync(
        MusicHoarderDbContext db, MockFileSystem files, LibraryPathTemplate template, IDestinationPathResolver? resolver = null, bool electAlbums = true)
        => Mover(db, files, resolver, electAlbums).MoveAsync(template, CancellationToken.None);

    private static LibraryFileMover Mover(MusicHoarderDbContext db, MockFileSystem files, IDestinationPathResolver? resolver = null, bool electAlbums = true)
        => new(db, resolver ?? new DestinationPathResolver(Options()), new AlbumIdentityReconciler(), new LibraryDestinationCleaner(files), files, Options(electAlbums), NullLogger<LibraryFileMover>.Instance);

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

        public string ResolvePath(SongMetadata song, AlbumIdentity? albumIdentity, LibraryPathTemplate template)
        {
            Interlocked.Exchange(ref _once, null)?.Invoke();
            return inner.ResolvePath(song, albumIdentity, template);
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

    private static MutableOptionsMonitor<MusicEnricherOptions> Options(bool electAlbums = true)
        => new(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            EnableAlbumIdentityReconciliation = electAlbums,
        });

    private static MusicHoarderDbContext NewContext()
        => new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
