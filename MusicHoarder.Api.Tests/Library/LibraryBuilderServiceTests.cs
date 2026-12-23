using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Persistence;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using System.Text.Json;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryBuilderServiceTests
{
    [Fact]
    public async Task ProcessNextBatchAsync_SkipsCopy_WhenDestinationExistsWithMatchingSize()
    {
        var sourcePath = "/source/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("12345"),
            [destinationPath] = new("12345")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Equal(0, result.Failed);
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.Null(song.LibraryBuildError);
        Assert.Empty(tagWriter.Paths);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_UsesTempFileAndRenamesOnSuccess()
    {
        var sourcePath = "/source/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.True(fileSystem.File.Exists(destinationPath));
        var usedTempPath = tagWriter.Paths.Single();
        Assert.Contains(".tmp.", usedTempPath, StringComparison.Ordinal);
        Assert.False(fileSystem.File.Exists(usedTempPath));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CreatesDestinationDirectory()
    {
        var sourcePath = "/source/track.mp3";
        var destinationDirectory = "/dest/Artist/2026 - Album";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.True(fileSystem.Directory.Exists(destinationDirectory));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_ContinuesWhenSingleFileFails()
    {
        var goodSource = "/source/good.mp3";
        var missingSource = "/source/missing.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [goodSource] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(goodSource, 5, "Good Track"));
        db.Songs.Add(CreateMatchedSong(missingSource, 5, "Missing Track"));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var songs = await db.Songs.OrderBy(s => s.Title).ToListAsync();

        Assert.Equal(1, result.Done);
        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Done, songs[0].LibraryBuildStatus);
        Assert.Equal(LibraryBuildStatus.Failed, songs[1].LibraryBuildStatus);
        Assert.False(string.IsNullOrWhiteSpace(songs[1].LibraryBuildError));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_ReconcilesLegacyArtistPath_AndPrunesEmptyDirectories()
    {
        var sourcePath = "/source/track.mp3";
        var legacyPath = "/dest/Artist A; Artist B/2026 - Album/01 - Track.mp3";
        var newPath = "/dest/Artist A/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [legacyPath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(
            sourcePath,
            5,
            title: "Track",
            artist: "Artist A; Artist B",
            albumArtist: "Artist A",
            libraryBuildStatus: LibraryBuildStatus.Done));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.True(fileSystem.File.Exists(newPath));
        Assert.False(fileSystem.File.Exists(legacyPath));
        Assert.Equal(newPath, song.DestinationPath);
        Assert.Null(song.PreviousDestinationPath);
        Assert.False(fileSystem.Directory.Exists("/dest/Artist A; Artist B/2026 - Album"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_OverwritesDestination_WhenExistingContentDiffers()
    {
        var sourcePath = "/source/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("12345"),
            [destinationPath] = new("different")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();
        var writtenSize = fileSystem.FileInfo.New(destinationPath).Length;

        Assert.Equal(1, result.Done);
        Assert.Equal(5, writtenSize);
        Assert.Equal(destinationPath, song.DestinationPath);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_PreservesUnknownFiles_WhenCleaningLegacyDirectories()
    {
        var sourcePath = "/source/track.mp3";
        var legacyPath = "/dest/Artist A; Artist B/2026 - Album/01 - Track.mp3";
        var unknownPath = "/dest/Artist A; Artist B/2026 - Album/notes.txt";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [legacyPath] = new("abcde"),
            [unknownPath] = new("keep me")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(
            sourcePath,
            5,
            title: "Track",
            artist: "Artist A; Artist B",
            albumArtist: "Artist A",
            libraryBuildStatus: LibraryBuildStatus.Done));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.True(fileSystem.File.Exists(unknownPath));
        Assert.True(fileSystem.Directory.Exists("/dest/Artist A; Artist B/2026 - Album"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RelocatesLegacyUnknownTitleFile_ToStemNamedPath()
    {
        // Pins the deliberate divergence between the two destination schemes: the legacy layout
        // used a shared "Unknown Title" fallback for untitled tracks, while the current layout
        // falls back to the source file name's stem (#379). A file written under the old name
        // must be found via the legacy path and relocated to the stem-named path.
        var sourcePath = "/source/leak_track_x.mp3";
        var legacyPath = "/dest/Artist/2026 - Album/01 - Unknown Title.mp3";
        var newPath = "/dest/Artist/2026 - Album/01 - leak_track_x.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [legacyPath] = new("abcde")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 5, libraryBuildStatus: LibraryBuildStatus.Done);
        song.Title = null;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var stored = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.True(fileSystem.File.Exists(newPath));
        Assert.False(fileSystem.File.Exists(legacyPath));
        Assert.Equal(newPath, stored.DestinationPath);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_MarksFailed_WhenTempCleanupDeleteThrows()
    {
        var sourcePath = "/source/track.mp3";
        var innerFileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });
        var fileSystem = new DeleteThrowingFileSystem(
            innerFileSystem,
            path => path.Contains(".tmp.", StringComparison.Ordinal));

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingThrowingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(0, result.Done);
        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Failed, song.LibraryBuildStatus);
        Assert.False(string.IsNullOrWhiteSpace(song.LibraryBuildError));
        Assert.Contains("tag writer exploded", song.LibraryBuildError, StringComparison.OrdinalIgnoreCase);
        var tempPath = Assert.Single(tagWriter.Paths);
        Assert.True(fileSystem.File.Exists(tempPath));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CancelledMidCopy_DeletesTempFile_AndNextBuildRetries()
    {
        // Stop all, or pausing the Build step, cancels the job token while a track is being copied. The
        // half-written temp must not stay in the album folder, where a media server would index it. The
        // source must be untouched, and the row must not count the cancel as a failed attempt: the next
        // run builds it.
        var sourcePath = "/source/track.mp3";
        var destinationDirectory = "/dest/Artist/2026 - Album";
        var destinationPath = $"{destinationDirectory}/01 - Track.mp3";
        using var cts = new CancellationTokenSource();
        var fileSystem = new CancelMidCopyFileSystem(
            new MockFileSystem(new Dictionary<string, MockFileData> { [sourcePath] = new("abcde") }),
            cts);

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ProcessNextBatchAsync(Guid.NewGuid(), cts.Token));

        var tempPath = Assert.IsType<string>(fileSystem.CancelledTempPath);
        Assert.True(fileSystem.TempExistedAtCancel);
        Assert.False(fileSystem.File.Exists(tempPath));
        Assert.Empty(fileSystem.Directory.GetFiles(destinationDirectory));
        Assert.Empty(tagWriter.Paths);
        Assert.Equal("abcde", fileSystem.File.ReadAllText(sourcePath));

        // The scope is gone in production, so read back only what was committed.
        db.ChangeTracker.Clear();
        var song = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        Assert.Equal(0, song.LibraryBuildAttempts);
        Assert.Null(song.LibraryBuildError);
        Assert.Null(song.DestinationPath);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.Done);
        db.ChangeTracker.Clear();
        song = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.Equal(destinationPath, song.DestinationPath);
        Assert.Equal("abcde", fileSystem.File.ReadAllText(destinationPath));
        Assert.Single(fileSystem.Directory.GetFiles(destinationDirectory));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CancelledMidTag_DeletesTempFile_AndNextBuildRetries()
    {
        // Cancelled after the copy committed Copied: the full-size temp still has to go, and Copied is a
        // non-Done status the build query re-selects.
        var sourcePath = "/source/track.mp3";
        var destinationDirectory = "/dest/Artist/2026 - Album";
        var destinationPath = $"{destinationDirectory}/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        var tagWriter = new CancellingTagWriter(cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService(db, fileSystem, tagWriter).ProcessNextBatchAsync(Guid.NewGuid(), cts.Token));

        var tempPath = Assert.Single(tagWriter.Paths);
        Assert.False(fileSystem.File.Exists(tempPath));
        Assert.Empty(fileSystem.Directory.GetFiles(destinationDirectory));

        db.ChangeTracker.Clear();
        var song = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Copied, song.LibraryBuildStatus);
        Assert.Equal(0, song.LibraryBuildAttempts);

        var result = await CreateService(db, fileSystem, new RecordingTagWriter())
            .ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.Done);
        db.ChangeTracker.Clear();
        song = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.Equal("abcde", fileSystem.File.ReadAllText(destinationPath));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CancelledDuringInPlaceRetag_KeepsTheBuiltFile()
    {
        // A re-tag writes its temp beside a destination that is already the library's copy. The cancel
        // cleanup must remove only the temp and leave that file alone.
        var sourcePath = "/source/track.mp3";
        var destinationDirectory = "/dest/Artist/2026 - Album";
        var destinationPath = $"{destinationDirectory}/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [destinationPath] = new("built")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 5, libraryBuildStatus: LibraryBuildStatus.Done);
        song.DestinationPath = destinationPath;
        song.RequeueForRetag();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        var tagWriter = new CancellingTagWriter(cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService(db, fileSystem, tagWriter).ProcessNextBatchAsync(Guid.NewGuid(), cts.Token));

        Assert.False(fileSystem.File.Exists(Assert.Single(tagWriter.Paths)));
        Assert.Equal("built", fileSystem.File.ReadAllText(destinationPath));
        Assert.Single(fileSystem.Directory.GetFiles(destinationDirectory));

        db.ChangeTracker.Clear();
        var reloaded = await db.Songs.SingleAsync();
        Assert.Equal(destinationPath, reloaded.DestinationPath);
        Assert.Equal(destinationPath, reloaded.PreviousDestinationPath);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RemovesOnlyThisSongsStaleTempFiles()
    {
        // A process killed mid-copy never reaches the cancel cleanup, and the sequence number in a temp's
        // name restarts with the process. So the rebuild sweeps the song's own leftovers, and nothing
        // that only looks like one.
        var sourcePath = "/source/track.mp3";
        var destinationDirectory = "/dest/Artist/2026 - Album";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 5);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        string[] stale =
        [
            $"{destinationDirectory}/01 - Track.tmp.{song.Id}.7.mp3",
            $"{destinationDirectory}/01 - Track.tmp.{song.Id}.123.mp3",
        ];
        string[] kept =
        [
            $"{destinationDirectory}/01 - Track.tmp.{song.Id + 1}.7.mp3", // another song's temp
            $"{destinationDirectory}/01 - Track.tmp.{song.Id}.7b.mp3",    // not a builder sequence
            $"{destinationDirectory}/01 - Track.tmp.{song.Id}.7.flac",    // another extension
            $"{destinationDirectory}/02 - Other.tmp.{song.Id}.7.mp3",     // another file name
        ];
        foreach (var path in stale.Concat(kept))
        {
            fileSystem.AddFile(path, new MockFileData("partial"));
        }

        var result = await CreateService(db, fileSystem, new RecordingTagWriter())
            .ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.Done);
        Assert.All(stale, path => Assert.False(fileSystem.File.Exists(path)));
        Assert.All(kept, path => Assert.True(fileSystem.File.Exists(path)));
        Assert.Equal("abcde", fileSystem.File.ReadAllText(sourcePath));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_QuarantinesImmediately_WhenSourceFileIsUnreadable()
    {
        // A file the tagger can't open at all (a corrupt/incomplete download — the Ogg Opus with no
        // OpusTags header seen in production) is broken bytes, not a transient write failure: every
        // retry copies the same file and fails identically. It must quarantine on the FIRST failure
        // instead of four more pointless copies, and with an error that names the file's problem
        // rather than TagLib's internal one.
        var sourcePath = "/source/track.opus";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new UnreadableFileTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Failed, song.LibraryBuildStatus);
        Assert.Equal(5, song.LibraryBuildAttempts);   // straight to MaxLibraryBuildAttempts
        Assert.Contains("Not a readable audio file", song.LibraryBuildError!, StringComparison.Ordinal);
        Assert.Single(tagWriter.Paths);

        // Quarantined: the next sweep must not select it again (that's the 5x churn this removes).
        var second = await service.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, second.TotalTracks);
        Assert.Single(tagWriter.Paths);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_KeepsCorruptFileQuarantined_AfterReEnrichment()
    {
        // The counterpart to the enrichment-gate skip: a REAL file failure must keep its quarantine even
        // when enrichment later re-runs and re-matches the row. Re-enrichment changes what the tags
        // would say, not the broken bytes underneath, so a fresh match must not buy the same corrupt
        // file another five copies. Only an explicit re-build (ResetLibraryBuild) reopens it.
        var sourcePath = "/source/track.opus";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new UnreadableFileTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Failed, song.LibraryBuildStatus);
        Assert.Equal(5, song.LibraryBuildAttempts);

        // Re-enrich: reset (which deliberately leaves build state alone) and land a new match the way
        // the orchestrator does — by flipping the status, not by resetting the build.
        song.ResetEnrichment();
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var after = await service.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, after.TotalTracks);
        Assert.Equal(LibraryBuildStatus.Failed, song.LibraryBuildStatus);
        Assert.Equal(5, song.LibraryBuildAttempts);
        Assert.Contains("Not a readable audio file", song.LibraryBuildError!, StringComparison.Ordinal);
        Assert.Single(tagWriter.Paths);                                      // never copied it again
    }

    [Fact]
    public async Task ProcessNextBatchAsync_ProcessesSingleCandidate_WhenDestinationCollidesWithinBatch()
    {
        var sourcePath1 = "/source/track1.mp3";
        var sourcePath2 = "/source/track2.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath1] = new("abcde"),
            [sourcePath2] = new("fghij")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath1, 5, title: "Unknown Title", artist: "Artist", albumArtist: "Artist"));
        db.Songs.Add(CreateMatchedSong(sourcePath2, 5, title: "Unknown Title", artist: "Artist", albumArtist: "Artist"));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();

        Assert.Equal(1, result.TotalTracks);
        Assert.Equal(1, result.Done);
        Assert.Equal(0, result.Failed);
        Assert.Equal(LibraryBuildStatus.Done, songs[0].LibraryBuildStatus);
        Assert.Equal(LibraryBuildStatus.Pending, songs[1].LibraryBuildStatus);
        Assert.Single(tagWriter.Paths);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RetagsInPlace_WhenDoneSongRequeuedForRetag()
    {
        // A Done song with a destination file is normally skipped by the build query. RequeueForRetag
        // flips it back to Pending while KEEPING DestinationPath, so the builder re-copies and re-tags
        // the file in place (same path). This is what the album-page "Re-tag" button drives.
        //
        // The destination here is the SAME size as the source — the realistic FLAC case, where padding
        // keeps a re-tagged file's size identical. Without the PreviousDestinationPath force-signal the
        // skip-copy fast path would mark it Done without re-tagging (the bug seen in production);
        // RequeueForRetag sets that signal so the rewrite actually happens.
        var sourcePath = "/source/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),     // 5 bytes (source)
            [destinationPath] = new("xxxxx") // same size -> skip-copy would fire without the force-signal
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 5, libraryBuildStatus: LibraryBuildStatus.Done);
        song.DestinationPath = destinationPath;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        song.RequeueForRetag();
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var reloaded = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Single(tagWriter.Paths); // it actually re-tagged (not skipped)
        Assert.Equal(LibraryBuildStatus.Done, reloaded.LibraryBuildStatus);
        Assert.Equal(destinationPath, reloaded.DestinationPath); // same path — in place
        Assert.Null(reloaded.PreviousDestinationPath);            // no folder move
    }

    [Fact]
    public async Task ProcessNextBatchAsync_HarmonizesAlbumIdentity_AcrossTracksOfOneFolder()
    {
        // Two tracks of one album (same artist/album/year -> same folder) that enriched to DIFFERENT
        // MusicBrainz releases. Without reconciliation Navidrome would split the album; here both must
        // be tagged with the single elected release id (the majority "rel-keep").
        var sourceA = "/source/a.mp3";
        var sourceB = "/source/b.mp3";
        var sourceC = "/source/c.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourceA] = new("aaaaa"),
            [sourceB] = new("bbbbb"),
            [sourceC] = new("ccccc")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourceA, 5, title: "T1", trackNumber: 1, musicBrainzReleaseId: "rel-keep", totalTracks: 12));
        db.Songs.Add(CreateMatchedSong(sourceB, 5, title: "T2", trackNumber: 2, musicBrainzReleaseId: "rel-keep", totalTracks: 12));
        db.Songs.Add(CreateMatchedSong(sourceC, 5, title: "T3", trackNumber: 3, musicBrainzReleaseId: "rel-stray", totalTracks: 3));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        var ids = tagWriter.IdentityBySource;
        Assert.Equal(3, ids.Count);
        Assert.All(ids.Values, identity => Assert.Equal("rel-keep", identity.MusicBrainzReleaseId));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_ExcludesDemoRows_FromBuildAndIdentityElection()
    {
        // Destination folder keys carry no owner segment, so a demo album with the same artist/album
        // resolves to the same folder as the owner's. The demo rows must neither build nor vote in
        // the folder's identity election (here they hold the majority release id and would win).
        var sourceA = "/source/a.mp3";
        var sourceB = "/source/b.mp3";
        var demoC = "/demo/c.mp3";
        var demoD = "/demo/d.mp3";
        var demoE = "/demo/e.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourceA] = new("aaaaa"),
            [sourceB] = new("bbbbb"),
            [demoC] = new("ccccc"),
            [demoD] = new("ddddd"),
            [demoE] = new("eeeee")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourceA, 5, title: "T1", trackNumber: 1, musicBrainzReleaseId: "rel-owner"));
        db.Songs.Add(CreateMatchedSong(sourceB, 5, title: "T2", trackNumber: 2, musicBrainzReleaseId: "rel-owner"));
        db.Songs.Add(CreateMatchedSong(demoC, 5, title: "T3", trackNumber: 3, musicBrainzReleaseId: "rel-demo",
            owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId));
        db.Songs.Add(CreateMatchedSong(demoD, 5, title: "T4", trackNumber: 4, musicBrainzReleaseId: "rel-demo",
            owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId));
        db.Songs.Add(CreateMatchedSong(demoE, 5, title: "T5", trackNumber: 5, musicBrainzReleaseId: "rel-demo",
            owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        // Only the owner's tracks were built, and their identity ignored the demo majority.
        Assert.Equal(new[] { sourceA, sourceB }, tagWriter.IdentityBySource.Keys.OrderBy(k => k).ToArray());
        Assert.All(tagWriter.IdentityBySource.Values, identity => Assert.Equal("rel-owner", identity.MusicBrainzReleaseId));

        var demoRows = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.OwnerUserId == MusicHoarder.Api.Auth.WellKnownUsers.DemoId)
            .ToListAsync();
        Assert.All(demoRows, s => Assert.Equal(LibraryBuildStatus.Pending, s.LibraryBuildStatus));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_KeepsPerSongIdentity_WhenReconciliationDisabled()
    {
        var sourceA = "/source/a.mp3";
        var sourceB = "/source/b.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourceA] = new("aaaaa"),
            [sourceB] = new("bbbbb")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourceA, 5, title: "T1", trackNumber: 1, musicBrainzReleaseId: "rel-aaa"));
        db.Songs.Add(CreateMatchedSong(sourceB, 5, title: "T2", trackNumber: 2, musicBrainzReleaseId: "rel-bbb"));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter, enableAlbumIdentityReconciliation: false);

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal("rel-aaa", tagWriter.IdentityBySource[sourceA].MusicBrainzReleaseId);
        Assert.Equal("rel-bbb", tagWriter.IdentityBySource[sourceB].MusicBrainzReleaseId);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_ElectsFromFullMembership_AcrossBatchBoundaries()
    {
        // batchSize=1 splits the album across two cycles. Each cycle must elect from the FULL pair, so
        // both tracks get the same identity even though they build in separate batches.
        var sourceA = "/source/a.mp3";
        var sourceB = "/source/b.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourceA] = new("aaaaa"),
            [sourceB] = new("bbbbb")
        });

        await using var db = CreateDbContext();
        // Two of "rel-keep" so the majority is unambiguous regardless of which one is in the slice.
        db.Songs.Add(CreateMatchedSong(sourceA, 5, title: "T1", trackNumber: 1, musicBrainzReleaseId: "rel-keep"));
        db.Songs.Add(CreateMatchedSong(sourceB, 5, title: "T2", trackNumber: 2, musicBrainzReleaseId: "rel-keep"));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter, batchSize: 1);

        await service.ProcessNextBatchAsync(Guid.NewGuid());
        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(2, tagWriter.IdentityBySource.Count);
        Assert.All(tagWriter.IdentityBySource.Values, identity => Assert.Equal("rel-keep", identity.MusicBrainzReleaseId));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_WritesAlbumCover_FromEmbeddedArt()
    {
        var sourcePath = "/source/track.mp3";
        var coverPath = "/dest/Artist/2026 - Album/cover.png";
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(
            db, fileSystem, new RecordingTagWriter(),
            new StubEmbeddedPictureReader(new EmbeddedPicture(pngBytes, "image/png")));

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.True(fileSystem.File.Exists(coverPath));
        Assert.Equal(pngBytes, await fileSystem.File.ReadAllBytesAsync(coverPath));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_WritesAlbumCover_FromSourceFolderImage()
    {
        var sourcePath = "/source/track.mp3";
        var sourceCover = "/source/cover.jpg";
        var destCover = "/dest/Artist/2026 - Album/cover.jpg";
        var jpgBytes = new byte[] { 0xFF, 0xD8, 0xFF, 9, 8, 7 };
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [sourceCover] = new(jpgBytes)
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        // No embedded art — the folder image in the source directory must win (Navidrome's order).
        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.True(fileSystem.File.Exists(destCover));
        Assert.Equal(jpgBytes, await fileSystem.File.ReadAllBytesAsync(destCover));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_DoesNotOverwriteExistingDestinationCover()
    {
        var sourcePath = "/source/track.mp3";
        var existingCover = "/dest/Artist/2026 - Album/cover.jpg";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [existingCover] = new("user-provided")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(
            db, fileSystem, new RecordingTagWriter(),
            new StubEmbeddedPictureReader(new EmbeddedPicture([0x89, 0x50, 0x4E, 0x47], "image/png")));

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        // The existing cover is left untouched and no second cover.* is added.
        Assert.Equal("user-provided", fileSystem.File.ReadAllText(existingCover));
        Assert.False(fileSystem.File.Exists("/dest/Artist/2026 - Album/cover.png"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_DoesNotWriteCover_ForUnreleasedTracks()
    {
        var sourcePath = "/source/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5, isUnreleased: true));
        await db.SaveChangesAsync();

        var service = CreateService(
            db, fileSystem, new RecordingTagWriter(),
            new StubEmbeddedPictureReader(new EmbeddedPicture([0x89, 0x50, 0x4E, 0x47], "image/png")));

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        // Unreleased folders mix unrelated singles — no shared cover is dropped in.
        Assert.False(fileSystem.File.Exists("/dest/Artist/Unreleased/cover.png"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RemovesOrphanCover_WhenAlbumFolderMoves()
    {
        var sourcePath = "/source/track.mp3";
        var legacyPath = "/dest/Artist A; Artist B/2026 - Album/01 - Track.mp3";
        var legacyCover = "/dest/Artist A; Artist B/2026 - Album/cover.jpg";
        var newPath = "/dest/Artist A/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [legacyPath] = new("abcde"),
            [legacyCover] = new("stale cover")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(
            sourcePath,
            5,
            title: "Track",
            artist: "Artist A; Artist B",
            albumArtist: "Artist A",
            libraryBuildStatus: LibraryBuildStatus.Done));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        // The track moved albums; the orphaned cover in the old folder is removed so the now-empty
        // folder gets pruned.
        Assert.True(fileSystem.File.Exists(newPath));
        Assert.False(fileSystem.File.Exists(legacyCover));
        Assert.False(fileSystem.Directory.Exists("/dest/Artist A; Artist B/2026 - Album"));
    }

    // --- Destination-write history capture (LibraryWriteEvent) ---

    [Fact]
    public async Task ProcessNextBatchAsync_RecordsWriteEvent_DiffedAgainstOriginal_OnFirstBuild()
    {
        var sourcePath = "/source/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 5);
        song.CaptureOriginalMetadata();   // originals = current (Album = "Album")
        song.Album = "Greatest Hits";     // an enrichment correction the first build will write
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        var events = await db.LibraryWriteEvents.ToListAsync();
        var albumChange = Assert.Single(events, e => e.FieldName == "Album");
        Assert.Equal(LibraryWriteEventKind.TrackTagsWritten, albumChange.Kind);
        Assert.Equal("Album", albumChange.OldValue);
        Assert.Equal("Greatest Hits", albumChange.NewValue);
        Assert.True(albumChange.IsAlbumIdentityField);
        Assert.Equal(song.Id, albumChange.SongId);

        var reloaded = await db.Songs.SingleAsync();
        Assert.False(string.IsNullOrEmpty(reloaded.LastWrittenTagsJson));
        Assert.NotNull(reloaded.LastWrittenAtUtc);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RecordsNoWriteEvents_OnSameSizeSkip()
    {
        var sourcePath = "/source/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("12345"),
            [destinationPath] = new("12345")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Empty(await db.LibraryWriteEvents.ToListAsync());
        var song = await db.Songs.SingleAsync();
        Assert.Null(song.LastWrittenTagsJson); // untouched — nothing was rewritten
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RecordsNoNewWriteEvents_OnNoOpRetag()
    {
        var sourcePath = "/source/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 5);
        song.CaptureOriginalMetadata();
        song.Album = "Greatest Hits";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());
        var afterFirst = await db.LibraryWriteEvents.CountAsync();

        // Re-tag with nothing changed: the diff against the just-written snapshot is empty.
        var built = await db.Songs.SingleAsync();
        built.RequeueForRetag();
        await db.SaveChangesAsync();

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(afterFirst, await db.LibraryWriteEvents.CountAsync());
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RecordsAlbumIdentityEvent_WhenRetagConsolidatesRelease()
    {
        // C was last written as the stray release; A and B (the majority) force reconciliation to elect
        // "rel-keep" for the folder. C's forced re-tag must record the release id moving rel-stray→rel-keep.
        var sourceA = "/source/a.mp3";
        var sourceB = "/source/b.mp3";
        var sourceC = "/source/c.mp3";
        var destC = "/dest/Artist/2026 - Album/03 - T3.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourceA] = new("aaaaa"),
            [sourceB] = new("bbbbb"),
            [sourceC] = new("ccccc")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourceA, 5, title: "T1", trackNumber: 1, musicBrainzReleaseId: "rel-keep"));
        db.Songs.Add(CreateMatchedSong(sourceB, 5, title: "T2", trackNumber: 2, musicBrainzReleaseId: "rel-keep"));

        var c = CreateMatchedSong(sourceC, 5, title: "T3", trackNumber: 3, musicBrainzReleaseId: "rel-stray",
            libraryBuildStatus: LibraryBuildStatus.Done);
        c.DestinationPath = destC;
        // Snapshot what C last wrote (its own stray identity), then force a re-tag.
        c.LastWrittenTagsJson = JsonSerializer.Serialize(WrittenTagSet.From(c, AlbumIdentity.FromSong(c)));
        c.RequeueForRetag();
        db.Songs.Add(c);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        var releaseChange = Assert.Single(
            await db.LibraryWriteEvents.Where(e => e.FieldName == "MusicBrainzReleaseId").ToListAsync());
        Assert.Equal(c.Id, releaseChange.SongId);
        Assert.Equal("rel-stray", releaseChange.OldValue);
        Assert.Equal("rel-keep", releaseChange.NewValue);
        Assert.True(releaseChange.IsAlbumIdentityField);

        // The re-tag must refresh the snapshot too: the next diff baselines against what was just
        // written (rel-keep), not the stale pre-consolidation tags.
        var reloadedC = await db.Songs.SingleAsync(s => s.Id == c.Id);
        Assert.NotNull(reloadedC.LastWrittenTagsJson);
        Assert.Contains("rel-keep", reloadedC.LastWrittenTagsJson);
        Assert.DoesNotContain("rel-stray", reloadedC.LastWrittenTagsJson);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RecordsCoverEvent_WhenCoverWritten()
    {
        var sourcePath = "/source/track.mp3";
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(
            db, fileSystem, new RecordingTagWriter(),
            new StubEmbeddedPictureReader(new EmbeddedPicture(pngBytes, "image/png")));

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        var cover = Assert.Single(
            await db.LibraryWriteEvents.Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten).ToListAsync());
        Assert.Equal("Cover", cover.FieldName);
        Assert.Equal("Album", cover.Album);
        Assert.Equal("/dest/Artist/2026 - Album", cover.AlbumFolder);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_FetchesExternalCover_WhenSourceHasNoArt()
    {
        var sourcePath = "/source/track.mp3";
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5, musicBrainzReleaseId: "rel-1"));
        await db.SaveChangesAsync();

        var fetcher = new StubExternalCoverArtFetcher
        {
            Result = new ExternalCoverArtFetchResult(new FetchedCoverArt(pngBytes, "image/png", "coverartarchive"), false),
        };
        var service = CreateService(db, fileSystem, new RecordingTagWriter(), externalFetcher: fetcher);

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        // The fetch was keyed by the reconciled identity's release MBID and album/artist names.
        var query = Assert.Single(fetcher.Calls);
        Assert.Equal("rel-1", query.MusicBrainzReleaseId);
        Assert.Equal("Album", query.Album);

        Assert.Equal(pngBytes, fileSystem.File.ReadAllBytes("/dest/Artist/2026 - Album/cover.png"));
        var cover = Assert.Single(
            await db.LibraryWriteEvents.Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten).ToListAsync());
        Assert.Equal("fetched:coverartarchive", cover.NewValue);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RecordsNoCoverEvent_WhenCoverAlreadyExists()
    {
        var sourcePath = "/source/track.mp3";
        var existingCover = "/dest/Artist/2026 - Album/cover.jpg";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde"),
            [existingCover] = new("user-provided")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var service = CreateService(
            db, fileSystem, new RecordingTagWriter(),
            new StubEmbeddedPictureReader(new EmbeddedPicture([0x89, 0x50, 0x4E, 0x47], "image/png")));

        await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Empty(await db.LibraryWriteEvents.Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten).ToListAsync());
    }

    [Fact]
    public async Task ProcessNextBatchAsync_FlagsFreshBuildAsDuplicate_WhenPositionAlreadyBuiltWithBetterQuality()
    {
        // A FLAC of track 1 is already built; a lower-quality OPUS re-encode of the same track would
        // resolve to a different file name (different extension), so without the position guard it
        // lands NEXT TO the FLAC instead of colliding with it.
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/new.opus"] = new("abcde"),
            ["/dest/Artist/2026 - Album/01 - Track.flac"] = new("flac-bytes")
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/old.flac", 10, libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.Extension = ".flac";
        occupant.DestinationPath = "/dest/Artist/2026 - Album/01 - Track.flac";
        var candidate = CreateMatchedSong("/source/new.opus", 5);
        candidate.Extension = ".opus";
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(0, result.TotalTracks);
        var flagged = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        Assert.True(flagged.IsDuplicate);
        Assert.Equal(occupant.Id, flagged.DuplicateOfId);
        Assert.Equal(LibraryBuildStatus.Pending, flagged.LibraryBuildStatus);
        Assert.False(fileSystem.File.Exists("/dest/Artist/2026 - Album/01 - Track.opus"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_AllowsSamePosition_WhenTitlesAreClearlyDifferentSongs()
    {
        // Two unrelated songs can share a track number through bad tags — the position guard must not
        // eat one of them; only a fuzzy-similar title makes a position conflict a duplicate.
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/new.opus"] = new("abcde"),
            ["/dest/Artist/2026 - Album/01 - Completely Different Song.flac"] = new("flac-bytes")
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/old.flac", 10, title: "Completely Different Song", libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.Extension = ".flac";
        occupant.DestinationPath = "/dest/Artist/2026 - Album/01 - Completely Different Song.flac";
        var candidate = CreateMatchedSong("/source/new.opus", 5);
        candidate.Extension = ".opus";
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.Done);
        var built = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        Assert.False(built.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, built.LibraryBuildStatus);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_StillBuilds_WhenFreshCopyIsHigherQualityThanBuiltOccupant()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/new.flac"] = new("flac-bytes"),
            ["/dest/Artist/2026 - Album/01 - Track.opus"] = new("opus-bytes")
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/old.opus", 5, libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.Extension = ".opus";
        occupant.DestinationPath = "/dest/Artist/2026 - Album/01 - Track.opus";
        var candidate = CreateMatchedSong("/source/new.flac", 10);
        candidate.Extension = ".flac";
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.Done);
        var built = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        Assert.False(built.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, built.LibraryBuildStatus);
        Assert.True(fileSystem.File.Exists("/dest/Artist/2026 - Album/01 - Track.flac"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_BuildsOnlyBestCopy_WhenTwoFreshCandidatesShareAPosition()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.flac"] = new("flac-bytes"),
            ["/source/track.opus"] = new("opus-bytes")
        });

        await using var db = CreateDbContext();
        var flac = CreateMatchedSong("/source/track.flac", 10);
        flac.Extension = ".flac";
        var opus = CreateMatchedSong("/source/track.opus", 5);
        opus.Extension = ".opus";
        db.Songs.AddRange(flac, opus);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        // First sweep: the FLAC wins the position, the OPUS is deferred (still pending, unflagged).
        var first = await service.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(1, first.TotalTracks);
        Assert.Equal(1, first.Done);
        Assert.Equal(LibraryBuildStatus.Done, (await db.Songs.SingleAsync(s => s.Id == flac.Id)).LibraryBuildStatus);
        var deferred = await db.Songs.SingleAsync(s => s.Id == opus.Id);
        Assert.False(deferred.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Pending, deferred.LibraryBuildStatus);

        // Second sweep: the FLAC now occupies the position, so the OPUS resolves to a duplicate.
        var second = await service.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, second.TotalTracks);
        var flagged = await db.Songs.SingleAsync(s => s.Id == opus.Id);
        Assert.True(flagged.IsDuplicate);
        Assert.Equal(flac.Id, flagged.DuplicateOfId);
        Assert.False(fileSystem.File.Exists("/dest/Artist/2026 - Album/01 - Track.opus"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_PositionGuard_HandlesMultiFolderBatch()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/dest/Artist A/2026 - Album A/01 - Track.flac"] = new("flac-a"),
            ["/source/a-new.opus"] = new("opus-a"),
            ["/dest/Artist B/2026 - Album B/01 - Track.opus"] = new("opus-b"),
            ["/source/b-new.flac"] = new("flac-b"),
            ["/source/c-new.mp3"] = new("mp3-c"),
        });

        await using var db = CreateDbContext();
        var occupantA = CreateMatchedSong("/source/a-old.flac", 10, artist: "Artist A", albumArtist: "Artist A", album: "Album A", libraryBuildStatus: LibraryBuildStatus.Done);
        occupantA.Extension = ".flac";
        occupantA.DestinationPath = "/dest/Artist A/2026 - Album A/01 - Track.flac";
        var candidateA = CreateMatchedSong("/source/a-new.opus", 5, artist: "Artist A", albumArtist: "Artist A", album: "Album A");
        candidateA.Extension = ".opus";

        var occupantB = CreateMatchedSong("/source/b-old.opus", 5, artist: "Artist B", albumArtist: "Artist B", album: "Album B", libraryBuildStatus: LibraryBuildStatus.Done);
        occupantB.Extension = ".opus";
        occupantB.DestinationPath = "/dest/Artist B/2026 - Album B/01 - Track.opus";
        var candidateB = CreateMatchedSong("/source/b-new.flac", 10, artist: "Artist B", albumArtist: "Artist B", album: "Album B");
        candidateB.Extension = ".flac";

        var candidateC = CreateMatchedSong("/source/c-new.mp3", 8, artist: "Artist C", albumArtist: "Artist C", album: "Album C");

        db.Songs.AddRange(occupantA, candidateA, occupantB, candidateB, candidateC);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(2, result.TotalTracks);
        Assert.Equal(2, result.Done);

        var storedA = await db.Songs.SingleAsync(s => s.Id == candidateA.Id);
        Assert.True(storedA.IsDuplicate);
        Assert.Equal(occupantA.Id, storedA.DuplicateOfId);
        Assert.False(fileSystem.File.Exists("/dest/Artist A/2026 - Album A/01 - Track.opus"));

        var storedB = await db.Songs.SingleAsync(s => s.Id == candidateB.Id);
        Assert.False(storedB.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, storedB.LibraryBuildStatus);
        Assert.True(fileSystem.File.Exists("/dest/Artist B/2026 - Album B/01 - Track.flac"));

        var storedC = await db.Songs.SingleAsync(s => s.Id == candidateC.Id);
        Assert.False(storedC.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, storedC.LibraryBuildStatus);
        Assert.True(fileSystem.File.Exists("/dest/Artist C/2026 - Album C/01 - Track.mp3"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_PositionGuard_DoesNotLeakNestedSubfolderOccupantIntoParentFolder()
    {
        // A built track in a nested subfolder shares the parent folder's prefix, but direct-child
        // filtering must keep it from colliding with a candidate in the parent folder — even when
        // both parent and nested folders are present in the same batch.
        const string parentPath = "/dest/Artist/2026 - Album/01 - Track.opus";
        const string nestedOccupantPath = "/dest/Artist/2026 - Album/Bonus/01 - Track.flac";
        const string nestedCandidatePath = "/dest/Artist/2026 - Album/Bonus/01 - Track.opus";

        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [nestedOccupantPath] = new("flac-nested"),
            ["/source/parent.opus"] = new("opus-parent"),
            ["/source/nested.opus"] = new("opus-nested"),
        });

        await using var db = CreateDbContext();
        var nestedOccupant = CreateMatchedSong("/source/nested-old.flac", 10, libraryBuildStatus: LibraryBuildStatus.Done);
        nestedOccupant.Extension = ".flac";
        nestedOccupant.DestinationPath = nestedOccupantPath;

        var parentCandidate = CreateMatchedSong("/source/parent.opus", 5);
        parentCandidate.Extension = ".opus";

        var nestedCandidate = CreateMatchedSong("/source/nested.opus", 5);
        nestedCandidate.Extension = ".opus";

        db.Songs.AddRange(nestedOccupant, parentCandidate, nestedCandidate);
        await db.SaveChangesAsync();

        var service = CreateService(
            db,
            fileSystem,
            new RecordingTagWriter(),
            wrapPathResolver: inner => new OverridePathResolver(
                inner,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["/source/parent.opus"] = parentPath,
                    ["/source/nested.opus"] = nestedCandidatePath,
                }));

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.TotalTracks);
        Assert.Equal(1, result.Done);

        var storedParent = await db.Songs.SingleAsync(s => s.Id == parentCandidate.Id);
        Assert.False(storedParent.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, storedParent.LibraryBuildStatus);
        Assert.True(fileSystem.File.Exists(parentPath));

        var storedNested = await db.Songs.SingleAsync(s => s.Id == nestedCandidate.Id);
        Assert.True(storedNested.IsDuplicate);
        Assert.Equal(nestedOccupant.Id, storedNested.DuplicateOfId);
        Assert.False(fileSystem.File.Exists(nestedCandidatePath));
    }

    [PostgresFact]
    public async Task ProcessNextBatchAsync_Postgres_BatchesPositionGuardIntoOneIndexBackedProjectedQuery()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();

        // Seed a catalog large enough for Postgres's planner to prefer IX_Songs_DestinationPath over a Seq Scan.
        const int backgroundSongs = 2000;
        var seedSongs = new List<SongMetadata>(backgroundSongs + 8);
        for (var i = 0; i < backgroundSongs; i++)
        {
            var song = CreateMatchedSong(
                $"/source/bg/album-{i / 10}/track-{i}.flac",
                1000 + i,
                title: $"Background Track {i}",
                artist: $"Background Artist {i / 10}",
                albumArtist: $"Background Artist {i / 10}",
                album: $"Background Album {i / 10}",
                trackNumber: (i % 10) + 1,
                libraryBuildStatus: LibraryBuildStatus.Done);
            song.Extension = ".flac";
            song.DestinationPath = $"/dest/Background Artist {i / 10}/2026 - Background Album {i / 10}/{(i % 10) + 1:D2} - Background Track {i}.flac";
            seedSongs.Add(song);
        }

        // Three target folders for the position guard + one exact-path occupant for the cross-batch path guard.
        var occupantA = CreateMatchedSong("/source/a-old.flac", 10, artist: "Artist A", albumArtist: "Artist A", album: "Album A", libraryBuildStatus: LibraryBuildStatus.Done);
        occupantA.Extension = ".flac";
        occupantA.DestinationPath = "/dest/Artist A/2026 - Album A/01 - Track.flac";

        var occupantB = CreateMatchedSong("/source/b-old.opus", 5, artist: "Artist B", albumArtist: "Artist B", album: "Album B", libraryBuildStatus: LibraryBuildStatus.Done);
        occupantB.Extension = ".opus";
        occupantB.DestinationPath = "/dest/Artist B/2026 - Album B/01 - Track.opus";

        var pathOccupant = CreateMatchedSong("/source/path-old.mp3", 10, title: "Path Track", artist: "Artist P", albumArtist: "Artist P", album: "Album P", libraryBuildStatus: LibraryBuildStatus.Done);
        pathOccupant.TrackNumber = null;
        pathOccupant.DestinationPath = "/dest/Artist P/2026 - Album P/Path Track.mp3";

        var candidateA = CreateMatchedSong("/source/a-new.opus", 5, artist: "Artist A", albumArtist: "Artist A", album: "Album A");
        candidateA.Extension = ".opus";

        var candidateB = CreateMatchedSong("/source/b-new.flac", 10, artist: "Artist B", albumArtist: "Artist B", album: "Album B");
        candidateB.Extension = ".flac";

        var candidateC = CreateMatchedSong("/source/c-new.mp3", 8, artist: "Artist C", albumArtist: "Artist C", album: "Album C");

        var pathCandidate = CreateMatchedSong("/source/path-new.mp3", 5, title: "Path Track", artist: "Artist P", albumArtist: "Artist P", album: "Album P");
        pathCandidate.TrackNumber = null;

        seedSongs.AddRange([occupantA, occupantB, pathOccupant, candidateA, candidateB, candidateC, pathCandidate]);

        await using (var seedDb = pg.NewContext())
        {
            seedDb.Songs.AddRange(seedSongs);
            await seedDb.SaveChangesAsync();
            await seedDb.Database.ExecuteSqlRawAsync("""ANALYZE "Songs";""");
        }

        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [occupantA.DestinationPath] = new("flac-a"),
            [occupantB.DestinationPath] = new("opus-b"),
            [pathOccupant.DestinationPath] = new("mp3-p"),
            ["/source/a-new.opus"] = new("opus-a"),
            ["/source/b-new.flac"] = new("flac-b"),
            ["/source/c-new.mp3"] = new("mp3-c"),
            ["/source/path-new.mp3"] = new("mp3-p-new"),
        });

        var interceptor = new SqlCaptureInterceptor();
        var tagWriter = new RecordingTagWriter();
        await using var dummyDb = pg.NewContext();
        var service = CreateService(
            dummyDb,
            fileSystem,
            tagWriter,
            scopeFactoryOverride: new PostgresScopeFactory(pg, tagWriter, interceptor));

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(2, result.TotalTracks);
        Assert.Equal(2, result.Done);

        // Verify the position guard ran a single parameterized query across all 3 distinct folders.
        var positionGuardQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"Songs\" ", StringComparison.Ordinal)
                && (q.Sql.Contains("\"DestinationPath\" LIKE ", StringComparison.OrdinalIgnoreCase)
                    || q.Sql.Contains("\"DestinationPath\" ^@ ", StringComparison.Ordinal)))
            .ToList();
        var positionQuery = Assert.Single(positionGuardQueries);
        Assert.True(positionQuery.Parameters.Count >= 3, $"Expected >= 3 parameterized folder prefixes, got {positionQuery.Parameters.Count}");
        Assert.DoesNotContain("/dest/Artist A/", positionQuery.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("/dest/Artist B/", positionQuery.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("/dest/Artist C/", positionQuery.Sql, StringComparison.Ordinal);

        // Verify narrow 9-column projection on position guard (no wide SongMetadata columns).
        var positionSelectClause = ExtractSelectClause(positionQuery.Sql);
        foreach (var col in new[] { "\"Id\"", "\"OwnerUserId\"", "\"DestinationPath\"", "\"DiscNumber\"", "\"TrackNumber\"", "\"Title\"", "\"FileSizeBytes\"", "\"Extension\"", "\"Bitrate\"" })
            Assert.Contains(col, positionSelectClause, StringComparison.Ordinal);
        foreach (var wideCol in new[] { "\"Fingerprint\"", "\"PlainLyrics\"", "\"SyncedLyrics\"", "\"LastWrittenTagsJson\"", "\"LyricsLineTimingJson\"" })
            Assert.DoesNotContain(wideCol, positionSelectClause, StringComparison.Ordinal);

        // Verify narrow 7-column projection on cross-batch path guard.
        var pathGuardQueries = interceptor.Captured
            .Where(q => q.Sql.Contains("FROM \"Songs\" ", StringComparison.Ordinal)
                && q.Sql.Contains("\"DestinationPath\" = ANY (", StringComparison.Ordinal))
            .ToList();
        var pathQuery = Assert.Single(pathGuardQueries);
        var pathSelectClause = ExtractSelectClause(pathQuery.Sql);
        foreach (var col in new[] { "\"Id\"", "\"OwnerUserId\"", "\"DestinationPath\"", "\"Title\"", "\"FileSizeBytes\"", "\"Extension\"", "\"Bitrate\"" })
            Assert.Contains(col, pathSelectClause, StringComparison.Ordinal);
        foreach (var wideCol in new[] { "\"Fingerprint\"", "\"PlainLyrics\"", "\"SyncedLyrics\"", "\"LastWrittenTagsJson\"", "\"LyricsLineTimingJson\"", "\"DiscNumber\"", "\"TrackNumber\"" })
            Assert.DoesNotContain(wideCol, pathSelectClause, StringComparison.Ordinal);

        // Verify EXPLAIN plans use IX_Songs_DestinationPath without a Seq Scan.
        await using var explainDb = pg.NewContext();
        await explainDb.Database.OpenConnectionAsync();
        var conn = explainDb.Database.GetDbConnection();

        foreach (var captured in new[] { positionQuery, pathQuery })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN (FORMAT JSON) " + captured.Sql;
            foreach (var (name, value) in captured.Parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }

            var json = (string)(await cmd.ExecuteScalarAsync())!;
            var (nodeTypes, indexNames) = CollectPlanDetails(json);

            Assert.DoesNotContain("Seq Scan", nodeTypes);
            Assert.Contains(nodeTypes, t => t is "Index Scan" or "Index Only Scan" or "Bitmap Index Scan");
            Assert.Contains("IX_Songs_DestinationPath", indexNames);
        }
    }

    // --- NeedsReview guard (issue #329 hot-loop) ---

    [Fact]
    public async Task ProcessNextBatchAsync_BuildsNeedsReviewTrack_WhenBuildNeedsReviewEnabled()
    {
        // With EnableBuildNeedsReview on, LibraryBuildQuery selects NeedsReview rows. The build MUST
        // actually build them — before the guard was aligned it rejected them WITHOUT persisting, so the
        // batch query re-selected them forever (built frozen, failed climbing 200/sec on prod, CPU burned).
        var sourcePath = "/source/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5, enrichmentStatus: EnrichmentStatus.NeedsReview));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter(), enableBuildNeedsReview: true);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Equal(0, result.Failed);
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.True(fileSystem.File.Exists("/dest/Artist/2026 - Album/01 - Track.mp3"));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_LeavesNeedsReviewTrackUntouched_WhenBuildNeedsReviewDisabled()
    {
        // The query doesn't select NeedsReview when the flag is off, so the row is neither built nor
        // failed — it just stays Pending. No spurious failure, no loop.
        var sourcePath = "/source/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5, enrichmentStatus: EnrichmentStatus.NeedsReview));
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter(), enableBuildNeedsReview: false);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var song = await db.Songs.SingleAsync();

        Assert.Equal(0, result.TotalTracks);
        Assert.Equal(0, result.Failed);
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        Assert.Equal(0, song.LibraryBuildAttempts);
    }

    // --- Deterministic album folder from elected identity (build hot-loop / split fix) ---

    [Fact]
    public async Task ProcessNextBatchAsync_ConsolidatesYearDriftedAlbum_IntoOneFolder_AndStaysDone()
    {
        // Two tracks of ONE album whose per-song enrichment disagrees on the year (2011 vs 2012). Per-song
        // routing would file them under different "year - Album" folders (a split that, with the heal loop
        // re-electing each run, keeps relocating the file — the production flap). The folder must instead
        // derive from the elected identity (year tie -> earliest, 2011), so both land in ONE folder and a
        // second build finds nothing to do — the album settles.
        var sourceA = "/source/a.mp3";
        var sourceB = "/source/b.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourceA] = new("aaaaa"),
            [sourceB] = new("bbbbb")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourceA, 5, title: "T1", trackNumber: 1, year: 2011));
        db.Songs.Add(CreateMatchedSong(sourceB, 5, title: "T2", trackNumber: 2, year: 2012));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var first = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();

        Assert.Equal(2, first.Done);
        Assert.All(songs, s => Assert.Equal(LibraryBuildStatus.Done, s.LibraryBuildStatus));
        // Both files landed in the SAME elected-year folder, not one per drifted year.
        Assert.All(songs, s => Assert.StartsWith("/dest/Artist/2011 - Album/", s.DestinationPath!, StringComparison.Ordinal));
        Assert.All(tagWriter.IdentityBySource.Values, id => Assert.Equal(2011, id.Year));

        // Nothing left to do: the album is settled, no relocation churn on the next sweep.
        var second = await service.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, second.TotalTracks);
        var reloaded = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.All(reloaded, s => Assert.Null(s.PreviousDestinationPath));
    }

    // --- Post-selection race: a candidate flips to non-Matched before build (#330) ---

    [Fact]
    public async Task ProcessNextBatchAsync_TwoCopiesResolveToSameDestinationPath_RetiresLoserInSameSweep()
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/track.mp3"] = new("small"),
            ["/source/b/track.mp3"] = new("much-bigger-bytes")
        });

        await using var db = CreateDbContext();
        // Same tags + same extension => byte-identical destination path, but two different source files
        // (a re-download from another folder). Different encodings never share a fingerprint, so the
        // fingerprint duplicate pass misses them and both reach the builder claiming the same file.
        var small = CreateMatchedSong("/source/a/track.mp3", 5);
        var big = CreateMatchedSong("/source/b/track.mp3", 500);
        db.Songs.AddRange(small, big);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        // The bigger copy wins the single destination file; the loser is retired as a duplicate in the
        // same sweep, so the two rows can never alternate over the file (the re-tag churn root cause).
        Assert.Equal(1, result.TotalTracks);
        Assert.Equal(1, result.Done);
        Assert.Equal(LibraryBuildStatus.Done, (await db.Songs.SingleAsync(s => s.Id == big.Id)).LibraryBuildStatus);
        var loser = await db.Songs.SingleAsync(s => s.Id == small.Id);
        Assert.True(loser.IsDuplicate);
        Assert.Equal(big.Id, loser.DuplicateOfId);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_LeavesBuildStateUntouched_WhenCandidateFlipsToNonMatchedBeforeBuild()
    {
        // A candidate is selected while Matched, but a concurrent enrichment change flips it before
        // ProcessTrackAsync re-reads it. Here the flip is to NeedsReview with EnableBuildNeedsReview off
        // (the default), so it is not buildable. The skip is an enrichment-gate outcome, not a file
        // problem: it must NOT count as a build attempt (the #330 stopgap did, and quarantined 1,100+
        // NeedsReview rows in production that then could never build once they were matched). The row's
        // build state stays exactly as selected, the next sweep can't re-select it (enrichment moved it
        // out of the query's set, so no hot-loop), and once it is Matched again it simply builds.
        var sourcePath = "/source/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("abcde")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(sourcePath, 5));
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        // Flip the song to NeedsReview from the per-track scope onward, modeling enrichment mutating the
        // row after the builder already selected it as a Matched candidate.
        var scopeFactory = new MutateFromSecondScopeFactory(db, tagWriter, mutate =>
        {
            mutate.Songs.IgnoreQueryFilters().First().EnrichmentStatus = EnrichmentStatus.NeedsReview;
            mutate.SaveChanges();
        });
        var flipping = CreateService(db, fileSystem, tagWriter, scopeFactoryOverride: scopeFactory);

        var result = await flipping.ProcessNextBatchAsync(Guid.NewGuid());

        var song = await db.Songs.SingleAsync();
        Assert.Equal(0, result.Done);
        Assert.Equal(1, result.Failed);                                      // the run reports the skip...
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);   // ...but the row is untouched
        Assert.Equal(0, song.LibraryBuildAttempts);                          // no progress toward quarantine
        Assert.Null(song.LibraryBuildError);
        Assert.Empty(tagWriter.Paths);                                       // never attempted a tag write

        // Still NeedsReview: the batch query excludes it, so a plain sweep finds nothing (no loop).
        var steady = CreateService(db, fileSystem, tagWriter);
        var idle = await steady.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(0, idle.TotalTracks);

        // Re-enrichment lands a match (the orchestrator flips the status without touching build state):
        // the very next sweep builds it — nothing left over from the gate skip holds it back.
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        await db.SaveChangesAsync();

        var built = await steady.ProcessNextBatchAsync(Guid.NewGuid());
        Assert.Equal(1, built.Done);
        Assert.Equal(LibraryBuildStatus.Done, song.LibraryBuildStatus);
        Assert.Single(tagWriter.Paths);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CrossBatchPathCollision_DifferentTitles_FailsBoundedWithoutOverwriting()
    {
        // A titleless candidate resolving (via its file-name fallback) onto a path a DIFFERENT
        // already-built song holds must neither overwrite that file nor mark itself Done pointing at
        // the other song's bytes — it fails bounded (visible + attempts-capped).
        var occupantDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/occupant.mp3"] = new("AAAAA"),
            [occupantDestination] = new("AAAAA"),
            ["/source/b/Track.mp3"] = new("BBBBBBB"),
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/a/occupant.mp3", 5, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.TrackNumber = null;
        occupant.DestinationPath = occupantDestination;
        var candidate = CreateMatchedSong("/source/b/Track.mp3", 7);
        candidate.Title = null;
        candidate.TrackNumber = null;
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedCandidate = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        var storedOccupant = await db.Songs.SingleAsync(s => s.Id == occupant.Id);
        Assert.Equal(LibraryBuildStatus.Failed, storedCandidate.LibraryBuildStatus);
        Assert.Contains("collision", storedCandidate.LibraryBuildError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, storedCandidate.LibraryBuildAttempts);
        Assert.False(storedCandidate.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, storedOccupant.LibraryBuildStatus);
        Assert.Equal("AAAAA", fileSystem.File.ReadAllText(occupantDestination));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_LegacySharedPath_RetagOfEitherRow_FailsWithoutOverwritingTheOther()
    {
        // Legacy shape: two live, different songs built before the path guards both hold one file.
        // Re-tagging either row must fail with a collision error naming the other row, and leave
        // the file's bytes alone, rather than rewrite the other song's audio.
        var sharedDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/track.mp3"] = new("AAAAA"),
            ["/source/b/other.mp3"] = new("BBBBBBB"),
            [sharedDestination] = new("BBBBBBB"),
        });

        await using var db = CreateDbContext();
        var retagged = CreateMatchedSong("/source/a/track.mp3", 5, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        retagged.TrackNumber = null;
        retagged.DestinationPath = sharedDestination;
        var other = CreateMatchedSong("/source/b/other.mp3", 7, title: "Something Else", libraryBuildStatus: LibraryBuildStatus.Done);
        other.TrackNumber = null;
        other.DestinationPath = sharedDestination;
        db.Songs.AddRange(retagged, other);
        await db.SaveChangesAsync();
        retagged.RequeueForRetag();
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedRetagged = await db.Songs.SingleAsync(s => s.Id == retagged.Id);
        var storedOther = await db.Songs.SingleAsync(s => s.Id == other.Id);
        Assert.Equal(0, result.Done);
        Assert.Equal(LibraryBuildStatus.Failed, storedRetagged.LibraryBuildStatus);
        Assert.Contains($"song {other.Id} already holds {sharedDestination}", storedRetagged.LibraryBuildError);
        Assert.False(storedRetagged.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, storedOther.LibraryBuildStatus);
        Assert.Equal(sharedDestination, storedOther.DestinationPath);
        Assert.Equal("BBBBBBB", fileSystem.File.ReadAllText(sharedDestination));
        Assert.Empty(tagWriter.Paths);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CrossBatchPathCollision_SameTitle_RetiresCandidateAsDuplicate()
    {
        // Same title on the occupied path == the same recording acquired twice; the already-built
        // (same-or-better) copy keeps the file and the candidate retires as its duplicate. No track
        // numbers, so the position guard can't be the thing catching this.
        var occupantDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/occupant.mp3"] = new("AAAAAAAAAA"),
            [occupantDestination] = new("AAAAAAAAAA"),
            ["/source/b/other.mp3"] = new("BBBBB"),
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/a/occupant.mp3", 10, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.TrackNumber = null;
        occupant.DestinationPath = occupantDestination;
        var candidate = CreateMatchedSong("/source/b/other.mp3", 5, title: "Track");
        candidate.TrackNumber = null;
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedCandidate = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        var storedOccupant = await db.Songs.SingleAsync(s => s.Id == occupant.Id);
        Assert.True(storedCandidate.IsDuplicate);
        Assert.Equal(occupant.Id, storedCandidate.DuplicateOfId);
        Assert.False(storedOccupant.IsDuplicate);
        Assert.Equal("AAAAAAAAAA", fileSystem.File.ReadAllText(occupantDestination));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_CrossBatchPathCollision_BetterCandidate_RetiresOccupantAndBuilds()
    {
        var occupantDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/occupant.mp3"] = new("AAAAA"),
            [occupantDestination] = new("AAAAA"),
            ["/source/b/other.mp3"] = new("BBBBBBBBBB"),
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/a/occupant.mp3", 5, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.TrackNumber = null;
        occupant.DestinationPath = occupantDestination;
        var candidate = CreateMatchedSong("/source/b/other.mp3", 10, title: "Track");
        candidate.TrackNumber = null;
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedCandidate = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        var storedOccupant = await db.Songs.SingleAsync(s => s.Id == occupant.Id);
        Assert.Equal(1, result.Done);
        Assert.Equal(LibraryBuildStatus.Done, storedCandidate.LibraryBuildStatus);
        Assert.Equal(occupantDestination, storedCandidate.DestinationPath);
        Assert.True(storedOccupant.IsDuplicate);
        Assert.Equal(candidate.Id, storedOccupant.DuplicateOfId);
        Assert.Equal("BBBBBBBBBB", fileSystem.File.ReadAllText(occupantDestination));
        // The retired occupant gives the path up: the file is the candidate's bytes now, and two rows
        // holding one path is what kept the staged-source release skipping the occupant forever.
        Assert.Null(storedOccupant.DestinationPath);
        Assert.Null(storedOccupant.PreviousDestinationPath);
        Assert.Equal(LibraryBuildStatus.Pending, storedOccupant.LibraryBuildStatus);
        Assert.Single(await db.Songs.Where(s => s.DestinationPath == occupantDestination).ToListAsync());
    }

    [Fact]
    public async Task ProcessNextBatchAsync_DuplicateStillHoldingThePath_GivesItUpWhenAnotherRowBuildsThere()
    {
        // Legacy shape: a row retired as a duplicate kept its DestinationPath. The cross-batch guard
        // ignores duplicates, so a candidate resolving to that path builds there; the duplicate must
        // not keep claiming the file the candidate now owns.
        var sharedDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/dup.mp3"] = new("AAAAA"),
            [sharedDestination] = new("AAAAA"),
            ["/source/b/keeper.mp3"] = new("BBBBBBBBBB"),
        });

        await using var db = CreateDbContext();
        var keeper = CreateMatchedSong("/source/b/keeper.mp3", 10, title: "Track");
        keeper.TrackNumber = null;
        db.Songs.Add(keeper);
        await db.SaveChangesAsync();
        var duplicate = CreateMatchedSong("/source/a/dup.mp3", 5, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        duplicate.TrackNumber = null;
        duplicate.DestinationPath = sharedDestination;
        duplicate.MarkAsDuplicate(keeper.Id, DuplicateFlagOwner.Detection);
        db.Songs.Add(duplicate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedKeeper = await db.Songs.SingleAsync(s => s.Id == keeper.Id);
        var storedDuplicate = await db.Songs.SingleAsync(s => s.Id == duplicate.Id);
        Assert.Equal(1, result.Done);
        Assert.Equal(sharedDestination, storedKeeper.DestinationPath);
        Assert.Null(storedDuplicate.DestinationPath);
        Assert.Null(storedDuplicate.PreviousDestinationPath);
        Assert.Equal(LibraryBuildStatus.Pending, storedDuplicate.LibraryBuildStatus);
        Assert.True(storedDuplicate.IsDuplicate);
        Assert.Equal("BBBBBBBBBB", fileSystem.File.ReadAllText(sharedDestination));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_DuplicateKeepsItsPath_WhenTheBuildOverItFails()
    {
        // The duplicate's claim is cleared only in the save that marks the new row Done: a build that
        // fails leaves the duplicate's file in place, so the duplicate must still point at it.
        var sharedDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/dup.mp3"] = new("AAAAA"),
            [sharedDestination] = new("AAAAA"),
            ["/source/b/keeper.mp3"] = new("BBBBBBBBBB"),
        });

        await using var db = CreateDbContext();
        var keeper = CreateMatchedSong("/source/b/keeper.mp3", 10, title: "Track");
        keeper.TrackNumber = null;
        db.Songs.Add(keeper);
        await db.SaveChangesAsync();
        var duplicate = CreateMatchedSong("/source/a/dup.mp3", 5, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        duplicate.TrackNumber = null;
        duplicate.DestinationPath = sharedDestination;
        duplicate.MarkAsDuplicate(keeper.Id, DuplicateFlagOwner.Detection);
        db.Songs.Add(duplicate);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingThrowingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedKeeper = await db.Songs.SingleAsync(s => s.Id == keeper.Id);
        var storedDuplicate = await db.Songs.SingleAsync(s => s.Id == duplicate.Id);
        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Failed, storedKeeper.LibraryBuildStatus);
        Assert.Equal(sharedDestination, storedDuplicate.DestinationPath);
        Assert.Equal(LibraryBuildStatus.Done, storedDuplicate.LibraryBuildStatus);
        Assert.Equal("AAAAA", fileSystem.File.ReadAllText(sharedDestination));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RefusesToOverwrite_WhenAnotherLiveRowStillOwnsTheDestination()
    {
        // The cross-batch guard let the better candidate take the occupant's path and retired the
        // occupant as its duplicate — then, before the track actually builds, something un-retires the
        // occupant (in production the fingerprint dedup sweep clears any flag its own clusters didn't
        // produce). The write must re-check ownership and fail bounded rather than overwrite that
        // row's file, and it must not mark itself Done over the other song's bytes either.
        var occupantDestination = "/dest/Artist/2026 - Album/Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/occupant.mp3"] = new("AAAAA"),
            [occupantDestination] = new("AAAAA"),
            ["/source/b/other.mp3"] = new("BBBBBBBBBB"),
        });

        await using var db = CreateDbContext();
        var occupant = CreateMatchedSong("/source/a/occupant.mp3", 5, title: "Track", libraryBuildStatus: LibraryBuildStatus.Done);
        occupant.TrackNumber = null;
        occupant.DestinationPath = occupantDestination;
        var candidate = CreateMatchedSong("/source/b/other.mp3", 10, title: "Track");
        candidate.TrackNumber = null;
        db.Songs.AddRange(occupant, candidate);
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var scopeFactory = new MutateFromSecondScopeFactory(db, tagWriter, mutate =>
        {
            mutate.Songs.IgnoreQueryFilters().Single(s => s.Id == occupant.Id).ClearDuplicate();
            mutate.SaveChanges();
        });
        var service = CreateService(db, fileSystem, tagWriter, scopeFactoryOverride: scopeFactory);
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedCandidate = await db.Songs.SingleAsync(s => s.Id == candidate.Id);
        var storedOccupant = await db.Songs.SingleAsync(s => s.Id == occupant.Id);
        Assert.Equal(0, result.Done);
        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Failed, storedCandidate.LibraryBuildStatus);
        Assert.Contains("collision", storedCandidate.LibraryBuildError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, storedCandidate.LibraryBuildAttempts);
        Assert.Null(storedCandidate.DestinationPath);
        Assert.False(storedOccupant.IsDuplicate);
        Assert.Equal(LibraryBuildStatus.Done, storedOccupant.LibraryBuildStatus);
        Assert.Equal("AAAAA", fileSystem.File.ReadAllText(occupantDestination));
        Assert.Empty(tagWriter.Paths);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_HoldsUpgradeProvisional_WhileItsRequestAwaitsIngest()
    {
        // A quality upgrade's download is scanned as a transient provisional row carrying the target's
        // tags, so it resolves to the SAME destination path as the target — and, being the bigger copy,
        // would win that file and retire the target as its duplicate. It must not take part in the
        // build at all while the upgrade request awaits ingest: the merge sweep decides its fate.
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/track.mp3"] = new("abcde"),
            ["/staging/upgrade.mp3"] = new("abcdefghij"),
        });

        await using var db = CreateDbContext();
        var target = CreateMatchedSong("/source/track.mp3", 5);
        var provisional = CreateMatchedSong("/staging/upgrade.mp3", 10);
        db.Songs.AddRange(target, provisional);
        await db.SaveChangesAsync();
        db.UpgradeRequests.Add(new UpgradeRequest
        {
            SongId = target.Id,
            OwnerUserId = target.OwnerUserId,
            Status = UpgradeRequestStatus.AwaitingIngest,
            DownloadedFilePath = "/staging/upgrade.mp3",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedTarget = await db.Songs.SingleAsync(s => s.Id == target.Id);
        var storedProvisional = await db.Songs.SingleAsync(s => s.Id == provisional.Id);
        Assert.Equal(1, result.TotalTracks);
        Assert.Equal(1, result.Done);
        Assert.Equal(LibraryBuildStatus.Done, storedTarget.LibraryBuildStatus);
        Assert.False(storedTarget.IsDuplicate);
        Assert.Equal("abcde", fileSystem.File.ReadAllText(storedTarget.DestinationPath!));
        Assert.Equal(LibraryBuildStatus.Pending, storedProvisional.LibraryBuildStatus);
        Assert.Null(storedProvisional.DestinationPath);
        Assert.False(storedProvisional.IsDuplicate);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RetagsReleasedRow_FromItsOwnDestinationCopy()
    {
        // Staged source is gone; the destination is the only copy. An in-place re-tag must copy from
        // it and end with the same bytes at the same path.
        var sourcePath = "/downloads/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [destinationPath] = new("library-bytes")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 13);
        song.MarkBuildDone(destinationPath);
        song.MarkSourceReleased();
        song.RequeueForRetag();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var tagWriter = new RecordingTagWriter();
        var service = CreateService(db, fileSystem, tagWriter);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var reloaded = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Equal(0, result.Failed);
        Assert.Equal(LibraryBuildStatus.Done, reloaded.LibraryBuildStatus);
        Assert.Equal(destinationPath, reloaded.DestinationPath);
        Assert.Null(reloaded.PreviousDestinationPath);
        Assert.NotNull(reloaded.SourceReleasedAtUtc);
        Assert.Equal("library-bytes", fileSystem.File.ReadAllText(destinationPath));
        Assert.Contains(".tmp.", tagWriter.Paths.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_RebuildsReleasedRow_FromPreviousDestination_WhenFolderMoves()
    {
        var sourcePath = "/downloads/track.mp3";
        var oldDestination = "/dest/Old Artist/2020 - Old Album/01 - Track.mp3";
        var newDestination = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [oldDestination] = new("library-bytes")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 13);
        song.MarkBuildDone(oldDestination);
        song.MarkSourceReleased();
        song.ResetLibraryBuild();   // e.g. artist credit healed → new folder
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var reloaded = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Equal(newDestination, reloaded.DestinationPath);
        Assert.Equal("library-bytes", fileSystem.File.ReadAllText(newDestination));
        Assert.False(fileSystem.File.Exists(oldDestination));
        Assert.False(fileSystem.Directory.Exists("/dest/Old Artist"));
        Assert.NotNull(reloaded.SourceReleasedAtUtc);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_KeepsTheOldFile_WhenAnotherRowStillHoldsItAfterAMove()
    {
        // Legacy shape: two live rows claim one library file (built before the path guards existed).
        // When one of them moves to a new folder, the old file is still the other row's only library
        // copy, so the move must leave it where it is rather than prune it as "its own old copy".
        var sharedDestination = "/dest/Old Artist/2020 - Old Album/01 - Track.mp3";
        var newDestination = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/track.mp3"] = new("AAAAA"),
            ["/source/b/track.mp3"] = new("BBBBB"),
            [sharedDestination] = new("BBBBB"),
        });

        await using var db = CreateDbContext();
        var mover = CreateMatchedSong("/source/a/track.mp3", 5);
        mover.MarkBuildDone(sharedDestination);
        mover.ResetLibraryBuild();   // e.g. artist credit healed → new folder
        var holder = CreateMatchedSong("/source/b/track.mp3", 5, libraryBuildStatus: LibraryBuildStatus.Done);
        holder.DestinationPath = sharedDestination;
        db.Songs.AddRange(mover, holder);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedMover = await db.Songs.SingleAsync(s => s.Id == mover.Id);
        var storedHolder = await db.Songs.SingleAsync(s => s.Id == holder.Id);
        Assert.Equal(1, result.Done);
        Assert.Equal(newDestination, storedMover.DestinationPath);
        Assert.Equal("AAAAA", fileSystem.File.ReadAllText(newDestination));
        Assert.Equal(sharedDestination, storedHolder.DestinationPath);
        Assert.Equal("BBBBB", fileSystem.File.ReadAllText(sharedDestination));
    }

    [Fact]
    public async Task ProcessNextBatchAsync_KeepsTheOldFile_WhenAReleasedRowWaitingToRebuildStillNeedsIt()
    {
        // The other row was reset (its path parked in PreviousDestinationPath) and its staged source
        // was released, so the shared file is the only copy it can rebuild from.
        var sharedDestination = "/dest/Old Artist/2020 - Old Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/track.mp3"] = new("AAAAA"),
            [sharedDestination] = new("BBBBB"),
        });

        await using var db = CreateDbContext();
        var mover = CreateMatchedSong("/source/a/track.mp3", 5);
        mover.MarkBuildDone(sharedDestination);
        mover.ResetLibraryBuild();
        var released = CreateMatchedSong("/source/b/track.mp3", 5, enrichmentStatus: EnrichmentStatus.NeedsReview);
        released.MarkBuildDone(sharedDestination);
        released.MarkSourceReleased();
        released.ResetLibraryBuild();
        db.Songs.AddRange(mover, released);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());
        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());

        var storedReleased = await db.Songs.SingleAsync(s => s.Id == released.Id);
        Assert.Equal(1, result.Done);
        Assert.Equal(sharedDestination, storedReleased.PreviousDestinationPath);
        Assert.Equal("BBBBB", fileSystem.File.ReadAllText(sharedDestination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessNextBatchAsync_KeepsTheOldFile_WhenAnotherLibraryPlaysItAsAStoredFile(bool played)
    {
        // The instance ran in hosted storage, which registered this library copy, and went back to folders.
        const string oldDestination = "/dest/Old Artist/2020 - Old Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/source/a/track.mp3"] = new("AAAAA"),
            [oldDestination] = new("BBBBB"),
        });
        await using var db = CreateDbContext();
        var asset = new AudioAsset { Sha256 = "a", StoragePath = oldDestination, SizeBytes = 5, Container = "mp3" };
        db.AudioAssets.Add(asset);
        var mover = CreateMatchedSong("/source/a/track.mp3", 5);
        mover.MarkBuildDone(oldDestination);
        mover.ResetLibraryBuild();
        mover.AudioAsset = asset;
        db.Songs.Add(mover);
        if (played)
        {
            var theirs = CreateMatchedSong("/content/a.mp3", 5, libraryBuildStatus: LibraryBuildStatus.Done, owner: Guid.NewGuid());
            theirs.AudioAsset = asset;
            db.Songs.Add(theirs);
        }
        await db.SaveChangesAsync();

        // The old file goes only after the row names the new one, so a stopped build loses neither.
        db.SavingChanges += (_, _) =>
        {
            if (db.Entry(mover).Property(s => s.DestinationPath).IsModified)
                Assert.True(fileSystem.File.Exists(oldDestination));
        };

        var result = await CreateService(db, fileSystem, new RecordingTagWriter()).ProcessNextBatchAsync(Guid.NewGuid());

        Assert.Equal(1, result.Done);
        Assert.Equal(played, fileSystem.File.Exists(oldDestination));
        Assert.Equal(played, (await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc is null);
        Assert.Equal(played, (await db.Songs.AsNoTracking().SingleAsync(s => s.Id == mover.Id)).AudioAssetId is not null);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_FailsClearly_WhenReleasedRowHasNoCopyLeft()
    {
        var sourcePath = "/downloads/track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>());

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 13);
        song.MarkBuildDone("/dest/Artist/2026 - Album/01 - Track.mp3");
        song.MarkSourceReleased();
        song.RequeueForRetag();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var reloaded = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Failed, reloaded.LibraryBuildStatus);
        Assert.Equal(1, reloaded.LibraryBuildAttempts);
        Assert.Contains("released", reloaded.LibraryBuildError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessNextBatchAsync_PrefersALiveSource_AndClearsAStaleReleasedMarker()
    {
        // A quality upgrade re-pointed SourcePath at a fresh staged file after the release stamped
        // the row: the new source must win and the marker must go.
        var sourcePath = "/downloads/track.mp3";
        var destinationPath = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [sourcePath] = new("upgraded-bytes"),
            [destinationPath] = new("library-bytes")
        });

        await using var db = CreateDbContext();
        var song = CreateMatchedSong(sourcePath, 14);
        song.MarkBuildDone(destinationPath);
        song.MarkSourceReleased();
        song.RequeueForRetag();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var service = CreateService(db, fileSystem, new RecordingTagWriter());

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var reloaded = await db.Songs.SingleAsync();

        Assert.Equal(1, result.Done);
        Assert.Null(reloaded.SourceReleasedAtUtc);
        Assert.Equal("upgraded-bytes", fileSystem.File.ReadAllText(destinationPath));
    }

    [Theory]
    [InlineData("/outside/Artist/2026 - Album/01 - Escape.mp3")]
    [InlineData("/dest/../outside/01 - Escape.mp3")]
    [InlineData("/dest-sibling/Artist/01 - Escape.mp3")]
    public async Task ProcessNextBatchAsync_RefusesDestinationOutsideLibraryRoot(string escapingPath)
    {
        var escapingSource = "/source/escape.mp3";
        var normalSource = "/source/track.mp3";
        var normalDestination = "/dest/Artist/2026 - Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [escapingSource] = new("abcde"),
            [normalSource] = new("fghij")
        });

        await using var db = CreateDbContext();
        db.Songs.Add(CreateMatchedSong(escapingSource, 5, title: "Escape", trackNumber: 1));
        db.Songs.Add(CreateMatchedSong(normalSource, 5, title: "Track", trackNumber: 1));
        await db.SaveChangesAsync();

        // Whatever the tags said, the resolver hands back a path outside /dest for one song; the builder
        // is the last line of defence before a directory or file is created.
        var service = CreateService(db, fileSystem, new RecordingTagWriter(),
            wrapPathResolver: real => new EscapingPathResolver(real, escapingSource, escapingPath));
        var pathsBefore = fileSystem.AllPaths.ToHashSet(StringComparer.Ordinal);

        var result = await service.ProcessNextBatchAsync(Guid.NewGuid());
        var escaping = await db.Songs.SingleAsync(s => s.SourcePath == escapingSource);
        var normal = await db.Songs.SingleAsync(s => s.SourcePath == normalSource);

        Assert.Equal(1, result.Failed);
        Assert.Equal(LibraryBuildStatus.Failed, escaping.LibraryBuildStatus);
        Assert.Equal("Destination path escapes the library root", escaping.LibraryBuildError);
        Assert.Null(escaping.DestinationPath);

        Assert.Equal(1, result.Done);
        Assert.Equal(LibraryBuildStatus.Done, normal.LibraryBuildStatus);
        Assert.Equal(normalDestination, normal.DestinationPath);
        Assert.True(fileSystem.File.Exists(normalDestination));

        // Everything the run created is inside the library root.
        Assert.All(fileSystem.AllPaths.Except(pathsBefore), path =>
            Assert.True(path == "/dest" || path.StartsWith("/dest/", StringComparison.Ordinal), $"Created outside the library root: {path}"));
        Assert.False(fileSystem.Directory.Exists("/outside"));
        Assert.False(fileSystem.Directory.Exists("/dest-sibling"));
    }

    private sealed class EscapingPathResolver(
        IDestinationPathResolver inner, string sourcePath, string escapingPath) : IDestinationPathResolver
    {
        public string ResolvePath(SongMetadata song) =>
            song.SourcePath == sourcePath ? escapingPath : inner.ResolvePath(song);

        public string ResolvePath(SongMetadata song, AlbumIdentity? albumIdentity) =>
            song.SourcePath == sourcePath ? escapingPath : inner.ResolvePath(song, albumIdentity);

        public string ResolveLegacyPath(SongMetadata song) =>
            song.SourcePath == sourcePath ? escapingPath : inner.ResolveLegacyPath(song);
    }

    private sealed class OverridePathResolver(
        IDestinationPathResolver inner, IReadOnlyDictionary<string, string> overrides) : IDestinationPathResolver
    {
        public string ResolvePath(SongMetadata song) =>
            overrides.TryGetValue(song.SourcePath, out var path) ? path : inner.ResolvePath(song);

        public string ResolvePath(SongMetadata song, AlbumIdentity? albumIdentity) =>
            overrides.TryGetValue(song.SourcePath, out var path) ? path : inner.ResolvePath(song, albumIdentity);

        public string ResolveLegacyPath(SongMetadata song) =>
            overrides.TryGetValue(song.SourcePath, out var path) ? path : inner.ResolveLegacyPath(song);
    }

    private sealed class PostgresScopeFactory(
        PostgresTestDatabase pg, ILibraryTagWriter tagWriter, IInterceptor interceptor) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var db = pg.NewContext(interceptors: interceptor);
            return new DisposableScope(db, new SingleScopeProvider(db, tagWriter));
        }

        private sealed class DisposableScope(MusicHoarderDbContext db, IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;

            public void Dispose() => db.Dispose();
        }
    }

    private sealed record CapturedQuery(string Sql, List<(string Name, object? Value)> Parameters);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<CapturedQuery> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var parameters = new List<(string, object?)>();
            foreach (DbParameter p in command.Parameters)
                parameters.Add((p.ParameterName, p.Value));
            Captured.Add(new CapturedQuery(command.CommandText, parameters));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static string ExtractSelectClause(string sql)
    {
        var fromIndex = sql.IndexOf("FROM ", StringComparison.OrdinalIgnoreCase);
        Assert.True(fromIndex > 0, $"Expected FROM clause in SQL: {sql}");
        return sql[..fromIndex];
    }

    private static (List<string> NodeTypes, List<string> IndexNames) CollectPlanDetails(string explainJson)
    {
        var nodeTypes = new List<string>();
        var indexNames = new List<string>();
        using var doc = JsonDocument.Parse(explainJson);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            if (root.TryGetProperty("Plan", out var plan))
                Walk(plan, nodeTypes, indexNames);
        }
        return (nodeTypes, indexNames);

        static void Walk(JsonElement node, List<string> types, List<string> indexes)
        {
            if (node.TryGetProperty("Node Type", out var typeProp) && typeProp.GetString() is { } t)
                types.Add(t);
            if (node.TryGetProperty("Index Name", out var indexProp) && indexProp.GetString() is { } idx)
                indexes.Add(idx);
            if (node.TryGetProperty("Plans", out var children))
            {
                foreach (var child in children.EnumerateArray())
                    Walk(child, types, indexes);
            }
        }
    }

    internal static LibraryBuilderService CreateService(
        MusicHoarderDbContext db,
        IFileSystem fileSystem,
        ILibraryTagWriter tagWriter,
        IEmbeddedPictureReader? embeddedReader = null,
        int batchSize = 100,
        bool enableAlbumIdentityReconciliation = true,
        IExternalCoverArtFetcher? externalFetcher = null,
        bool enableBuildNeedsReview = false,
        IServiceScopeFactory? scopeFactoryOverride = null,
        Func<IDestinationPathResolver, IDestinationPathResolver>? wrapPathResolver = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            LibraryBuilderBatchSize = batchSize,
            LibraryBuilderWorkerConcurrency = 1,
            LibraryBuilderIdleDelaySeconds = 20,
            EnableAlbumIdentityReconciliation = enableAlbumIdentityReconciliation,
            EnableBuildNeedsReview = enableBuildNeedsReview
        });

        IDestinationPathResolver pathResolver = new DestinationPathResolver(options);
        if (wrapPathResolver is not null)
            pathResolver = wrapPathResolver(pathResolver);
        var scopeFactory = scopeFactoryOverride ?? new SingleScopeFactory(db, tagWriter);

        var cleaner = new LibraryDestinationCleaner(fileSystem);

        // Use the real resolver/writer over the mock filesystem so folder-image detection/writing is
        // exercised end-to-end; the embedded-picture reader (which would touch TagLib) is faked.
        var coverResolver = new CoverArtResolver(fileSystem, embeddedReader ?? new StubEmbeddedPictureReader());
        var coverWriter = new AlbumCoverWriter(
            fileSystem, coverResolver, externalFetcher ?? new StubExternalCoverArtFetcher(),
            new CoverResolutionCache(), new StubCoverThumbnailService(), options,
            NullLogger<AlbumCoverWriter>.Instance);

        return new LibraryBuilderService(
            scopeFactory,
            pathResolver,
            fileSystem,
            cleaner,
            Assets.TestAudioAssets.Registry(options),
            tagWriter,
            coverWriter,
            new AlbumIdentityReconciler(),
            options,
            TestPipelineMetrics.Create(),
            new NoOpTrackSyncEnqueuer(),
            NullLogger<LibraryBuilderService>.Instance);
    }

    internal static SongMetadata CreateMatchedSong(
        string sourcePath,
        long size,
        string title = "Track",
        string artist = "Artist",
        string albumArtist = "Artist",
        LibraryBuildStatus libraryBuildStatus = LibraryBuildStatus.Pending,
        bool isUnreleased = false,
        int trackNumber = 1,
        string? musicBrainzReleaseId = null,
        int? totalTracks = null,
        int? totalDiscs = null,
        Guid? owner = null,
        string album = "Album",
        int? year = 2026,
        EnrichmentStatus enrichmentStatus = EnrichmentStatus.Matched)
    {
        return new SongMetadata
        {
            OwnerUserId = owner ?? MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = ".mp3",
            FileSizeBytes = size,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = artist,
            AlbumArtist = albumArtist,
            Album = album,
            Title = title,
            Year = year,
            TrackNumber = trackNumber,
            MusicBrainzReleaseId = musicBrainzReleaseId,
            TotalTracks = totalTracks,
            TotalDiscs = totalDiscs,
            IsUnreleased = isUnreleased,
            EnrichmentStatus = enrichmentStatus,
            LibraryBuildStatus = libraryBuildStatus
        };
    }

    internal static MusicHoarderDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    internal sealed class RecordingTagWriter : ILibraryTagWriter
    {
        public List<string> Paths { get; } = [];
        // The album identity each track was tagged with, keyed by source path (the temp path varies).
        public Dictionary<string, AlbumIdentity> IdentityBySource { get; } = new(StringComparer.Ordinal);

        public Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Add(path);
            IdentityBySource[song.SourcePath] = albumIdentity;
            return Task.CompletedTask;
        }
    }

    // Stands in for the TagLib-backed reader (which would hit the real disk). Returns a fixed
    // embedded picture for every file, or null to model files with no embedded art.
    private sealed class StubEmbeddedPictureReader(EmbeddedPicture? picture = null) : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string filePath) => picture;
    }

    private sealed class RecordingThrowingTagWriter : ILibraryTagWriter
    {
        public List<string> Paths { get; } = [];

        public Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Add(path);
            throw new IOException("tag writer exploded");
        }
    }

    // Models Stop / Pause landing while the builder tags the temp file (after the copy committed).
    private sealed class CancellingTagWriter(CancellationTokenSource cts) : ILibraryTagWriter
    {
        public List<string> Paths { get; } = [];

        public Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default)
        {
            Paths.Add(path);
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    // Models Stop / Pause landing mid-copy: the first write into a builder temp file lands its bytes on
    // disk, then cancels the job token and surfaces it from that write, as a real copy observes the
    // token between chunks. It fires once, so a follow-up build runs clean.
    private sealed class CancelMidCopyFileSystem : IFileSystem
    {
        private readonly IFileSystem inner;

        public CancelMidCopyFileSystem(IFileSystem inner, CancellationTokenSource cts)
        {
            this.inner = inner;
            var proxy = DispatchProxy.Create<IFile, CancelMidCopyFileProxy>();
            var typedProxy = (CancelMidCopyFileProxy)(object)proxy;
            typedProxy.Inner = inner.File;
            typedProxy.OnTempWritten = path =>
            {
                CancelledTempPath = path;
                TempExistedAtCancel = inner.File.Exists(path);
                cts.Cancel();
            };
            File = proxy;
        }

        public string? CancelledTempPath { get; private set; }
        public bool TempExistedAtCancel { get; private set; }

        public IDirectory Directory => inner.Directory;
        public IFile File { get; }
        public IFileInfoFactory FileInfo => inner.FileInfo;
        public IFileVersionInfoFactory FileVersionInfo => inner.FileVersionInfo;
        public IRandomAccess RandomAccess => inner.RandomAccess;
        public IPath Path => inner.Path;
        public IDirectoryInfoFactory DirectoryInfo => inner.DirectoryInfo;
        public IDriveInfoFactory DriveInfo => inner.DriveInfo;
        public IFileStreamFactory FileStream => inner.FileStream;
        public IFileSystemWatcherFactory FileSystemWatcher => inner.FileSystemWatcher;
    }

    private class CancelMidCopyFileProxy : DispatchProxy
    {
        private bool fired;

        public IFile Inner { get; set; } = default!;
        public Action<string> OnTempWritten { get; set; } = _ => { };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                throw new InvalidOperationException("Proxy method metadata is missing.");
            }

            object? result;
            try
            {
                result = targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }

            if (!fired
                && targetMethod.Name == nameof(IFile.Open)
                && args is [string path, ..]
                && path.Contains(".tmp.", StringComparison.Ordinal)
                && result is FileSystemStream stream)
            {
                fired = true;
                return new CancelOnWriteStream(stream, path, () => OnTempWritten(path));
            }

            return result;
        }
    }

    private sealed class CancelOnWriteStream(FileSystemStream inner, string path, Action cancel)
        : FileSystemStream(inner, path, isAsync: true)
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            await base.FlushAsync(cancellationToken);
            cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // Models TagLibLibraryTagWriter meeting a file whose container it cannot open at all.
    private sealed class UnreadableFileTagWriter : ILibraryTagWriter
    {
        public List<string> Paths { get; } = [];

        public Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Add(path);
            throw new UnreadableAudioFileException(path, new ArgumentNullException(paramName: null, message: "Simulated unreadable tag data"));
        }
    }

    private sealed class DeleteThrowingFileSystem : IFileSystem
    {
        private readonly IFileSystem inner;

        public DeleteThrowingFileSystem(IFileSystem inner, Func<string, bool> shouldThrowDelete)
        {
            this.inner = inner;
            var proxy = DispatchProxy.Create<IFile, DeleteThrowingFileProxy>();
            var typedProxy = (DeleteThrowingFileProxy)(object)proxy;
            typedProxy.Inner = inner.File;
            typedProxy.ShouldThrowDelete = shouldThrowDelete;
            File = proxy;
        }

        public IDirectory Directory => inner.Directory;
        public IFile File { get; }
        public IFileInfoFactory FileInfo => inner.FileInfo;
        public IFileVersionInfoFactory FileVersionInfo => inner.FileVersionInfo;
        public IRandomAccess RandomAccess => inner.RandomAccess;
        public IPath Path => inner.Path;
        public IDirectoryInfoFactory DirectoryInfo => inner.DirectoryInfo;
        public IDriveInfoFactory DriveInfo => inner.DriveInfo;
        public IFileStreamFactory FileStream => inner.FileStream;
        public IFileSystemWatcherFactory FileSystemWatcher => inner.FileSystemWatcher;
    }

    private class DeleteThrowingFileProxy : DispatchProxy
    {
        public IFile Inner { get; set; } = default!;
        public Func<string, bool> ShouldThrowDelete { get; set; } = _ => false;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                throw new InvalidOperationException("Proxy method metadata is missing.");
            }

            if (targetMethod.Name == nameof(IFile.Delete)
                && args is [{ } firstArg, ..]
                && firstArg is string path
                && ShouldThrowDelete(path))
            {
                throw new IOException($"Resource busy : '{path}'");
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private sealed class SingleScopeFactory(MusicHoarderDbContext db, ILibraryTagWriter tagWriter)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new SingleScope(new SingleScopeProvider(db, tagWriter));
    }

    // Hands out the shared context, but from the SECOND scope onward first applies a mutation —
    // modeling another actor changing rows after the builder selected its candidates and ran its
    // guards (scope 1: candidate query) but before ProcessTrackAsync re-reads them (scope 2+).
    internal sealed class MutateFromSecondScopeFactory(
        MusicHoarderDbContext db, ILibraryTagWriter tagWriter, Action<MusicHoarderDbContext> mutate)
        : IServiceScopeFactory
    {
        private int scopeCount;

        public IServiceScope CreateScope()
        {
            if (Interlocked.Increment(ref scopeCount) >= 2)
            {
                mutate(db);
            }
            return new SingleScope(new SingleScopeProvider(db, tagWriter));
        }
    }

    private sealed class SingleScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;

        public void Dispose()
        {
        }
    }

    private sealed class SingleScopeProvider(MusicHoarderDbContext db, ILibraryTagWriter tagWriter) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(MusicHoarderDbContext)) return db;
            if (serviceType == typeof(ILibraryTagWriter)) return tagWriter;
            return null;
        }
    }

    private sealed class NoOpTrackSyncEnqueuer : MusicHoarder.Api.Sync.ITrackSyncEnqueuer
    {
        public void TryEnqueue(int songId, Guid ownerUserId) { }
    }
}
