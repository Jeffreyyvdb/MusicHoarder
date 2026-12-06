using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Scanner;

/// <summary>
/// IndexService ORs a sibling cover/folder/front.* image into <c>HasCoverArt</c> after the per-file
/// scan (the scanner itself only sees embedded art). IndexService enumerates the real filesystem,
/// so these tests use a real temp directory rather than MockFileSystem.
/// </summary>
public class IndexServiceTests : IDisposable
{
    private readonly string tempDir =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mh-indextest-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public async Task Index_SetsHasCoverArt_FromSiblingFolderImage()
    {
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "track.mp3"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "cover.jpg"), [0xFF, 0xD8]);

        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.True(row.HasCoverArt);
    }

    [Fact]
    public async Task Index_LeavesHasCoverArtFalse_WithoutFolderImageOrEmbeddedArt()
    {
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "track.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.False(row.HasCoverArt);
    }

    [Fact]
    public async Task Index_SkipsDotFilesAndDotDirectories()
    {
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "track.mp3"), [1, 2, 3]);
        var incoming = Directory.CreateDirectory(Path.Combine(tempDir, ".incoming")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(incoming, "halfwritten.flac"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "._resourcefork.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.TotalFiles);
        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.EndsWith("track.mp3", row.SourcePath);
    }

    [Theory]
    [InlineData("/root/.incoming/file.flac", "/root/", true)]
    [InlineData("/root/sub/.hidden/file.flac", "/root/", true)]
    [InlineData("/root/._file.mp3", "/root/", true)]
    [InlineData("/root/Artist/file.flac", "/root/", false)]
    [InlineData("/srv/.media/music/file.flac", "/srv/.media/music/", false)] // dot in the ROOT doesn't count
    public void HasHiddenSegment_OnlyFlagsSegmentsBelowRoot(string file, string root, bool expected)
    {
        Assert.Equal(expected, IndexService.HasHiddenSegment(file, root));
    }

    [Fact]
    public async Task Index_ScopesDeletionToScannedRoot_LeavingOtherRootsUntouched()
    {
        // Two source roots: the read-only library (rootA) and the writable download dir (rootB).
        // Scanning rootB must reconcile deletions only within rootB — songs under rootA must survive
        // even though they aren't discovered by this scan (otherwise an offline source root, or a
        // download-only scan, would wipe the whole library).
        var rootA = Directory.CreateDirectory(Path.Combine(tempDir, "rootA")).FullName;
        var rootB = Directory.CreateDirectory(Path.Combine(tempDir, "rootB")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(rootB, "present.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        // A library song under rootA (not part of this scan) and a now-missing song under rootB.
        db.Songs.Add(Seed(Path.Combine(rootA, "library.mp3").Replace('\\', '/')));
        db.Songs.Add(Seed(Path.Combine(rootB, "gone.mp3").Replace('\\', '/')));
        await db.SaveChangesAsync();

        await CreateService(db).IndexAsync(Guid.NewGuid(), rootB);

        var rows = await db.Songs.IgnoreQueryFilters().ToListAsync();
        var libraryRow = rows.Single(r => r.SourcePath.EndsWith("library.mp3"));
        var goneRow = rows.Single(r => r.SourcePath.EndsWith("gone.mp3"));

        Assert.Null(libraryRow.DeletedAtUtc);       // different root — untouched
        Assert.NotNull(goneRow.DeletedAtUtc);        // scanned root, missing on disk — soft-deleted
        Assert.Contains(rows, r => r.SourcePath.EndsWith("present.mp3")); // newly discovered
    }

    [Fact]
    public async Task Index_PreservesAcquiredAtUtc_WhenAChangedFileIsReindexed()
    {
        // The point of AcquiredAtUtc: an external tag edit makes the file "changed", which re-indexes the
        // row — bumping IndexedAtUtc and clearing LibraryBuiltAtUtc. Neither may drag a long-owned track
        // back to the top of "recently added".
        var path = Path.Combine(tempDir, "track.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        var acquired = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        await using var db = NewContext();
        var seeded = Seed(path.Replace('\\', '/'));
        seeded.AcquiredAtUtc = acquired;
        seeded.IndexedAtUtc = acquired;
        seeded.FileSizeBytes = 999;                       // differs from disk → counts as changed
        seeded.LibraryBuiltAtUtc = DateTime.UtcNow;
        db.Songs.Add(seeded);
        await db.SaveChangesAsync();

        await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(3, row.FileSizeBytes);               // it really was re-indexed
        Assert.True(row.IndexedAtUtc > acquired);         // ...so the index stamp moved
        Assert.Null(row.LibraryBuiltAtUtc);               // ...and the build stamp was cleared
        Assert.Equal(acquired, row.AcquiredAtUtc);        // but the acquisition time stands still
    }

    [Fact]
    public async Task Index_BackfillsAcquiredAtUtc_OnRowsPredatingTheColumn()
    {
        var path = Path.Combine(tempDir, "track.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        await using var db = NewContext();
        var seeded = Seed(path.Replace('\\', '/'));
        seeded.AcquiredAtUtc = null;
        seeded.FileSizeBytes = 999;
        db.Songs.Add(seeded);
        await db.SaveChangesAsync();

        await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(row.AcquiredAtUtc);
    }

    [Fact]
    public async Task Index_DoesNotSoftDeleteRow_WhoseStagedSourceWasReleased()
    {
        // A released row's file is *meant* to be gone (its library copy is the only one). The scan must
        // still soft-delete an ordinary missing file next to it.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "downloads")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(root, "present.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        var released = Seed(Path.Combine(root, "released.mp3").Replace('\\', '/'));
        released.MarkBuildDone("/dest/Artist/Album/01 - Released.mp3");
        released.MarkSourceReleased();
        db.Songs.Add(released);
        db.Songs.Add(Seed(Path.Combine(root, "gone.mp3").Replace('\\', '/')));
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        var rows = await db.Songs.IgnoreQueryFilters().ToListAsync();
        var releasedRow = rows.Single(r => r.SourcePath.EndsWith("released.mp3"));
        var goneRow = rows.Single(r => r.SourcePath.EndsWith("gone.mp3"));
        Assert.Null(releasedRow.DeletedAtUtc);
        Assert.Equal(LibraryBuildStatus.Done, releasedRow.LibraryBuildStatus);
        Assert.NotNull(goneRow.DeletedAtUtc);
        Assert.Equal(1, result.DeletedFiles);
        Assert.Equal(0, result.ChangedFiles);
    }

    [Fact]
    public async Task Index_ClearsReleasedMarker_WhenAFileReappearsAtTheSamePath()
    {
        var path = Path.Combine(tempDir, "back.mp3").Replace('\\', '/');
        await using var db = NewContext();
        var row = Seed(path);
        row.MarkBuildDone("/dest/Artist/Album/01 - Back.mp3");
        row.MarkSourceReleased();
        db.Songs.Add(row);
        await db.SaveChangesAsync();

        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var reloaded = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Null(reloaded.SourceReleasedAtUtc);
        Assert.Null(reloaded.DeletedAtUtc);
        // Treated as a changed file: the builder re-copies from the fresh source next time.
        Assert.Equal(LibraryBuildStatus.Pending, reloaded.LibraryBuildStatus);
        Assert.Equal("/dest/Artist/Album/01 - Back.mp3", reloaded.PreviousDestinationPath);
    }

    [Fact]
    public async Task Index_KeepsEveryRow_WhenTheRootComesBackEmpty()
    {
        // A network share that fails to mount leaves its mountpoint behind as an empty directory: the
        // root still exists, so the scan runs, finds nothing and must not read that as "every song was
        // deleted".
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        foreach (var file in files) File.Delete(file);
        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.True(Directory.Exists(root));
        Assert.Equal((0, 0), (result.TotalFiles, result.DeletedFiles));
        Assert.Equal(50, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_SoftDeletesAFewRemovedFiles()
    {
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        foreach (var file in files.Take(3)) File.Delete(file);
        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((47, 3), (result.TotalFiles, result.DeletedFiles));
        Assert.Equal(47, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_KeepsEveryRow_WhenMoreThanTheAllowedShareOfARootGoesMissing()
    {
        // An unreadable subtree is skipped by the enumeration without an error, so a share that lost
        // part of its tree looks the same as one whose files were deleted.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        foreach (var file in files.Take(30)) File.Delete(file);
        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((20, 0), (result.TotalFiles, result.DeletedFiles));
        Assert.Equal(50, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_ReconcilesExactly_OnceAPartlyUnreadableRootHeals_EvenAfterFilesMoved()
    {
        // While 20 of 50 files are unreadable, the other 30 move to new paths. The scan must not index
        // the moved files under their new paths while the old rows stay: those extra rows would keep the
        // root over the limit once it heals, and the old rows would never be cleared.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        var aside = Directory.CreateDirectory(Path.Combine(tempDir, "unreadable")).FullName;
        foreach (var file in files.Take(20)) File.Move(file, Path.Combine(aside, Path.GetFileName(file)));
        var album = Directory.CreateDirectory(Path.Combine(root, "Album")).FullName;
        foreach (var file in files.Skip(20)) File.Move(file, Path.Combine(album, Path.GetFileName(file)));
        var guarded = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((30, 0, 0), (guarded.TotalFiles, guarded.NewFiles, guarded.DeletedFiles));
        Assert.Equal(50, await db.Songs.IgnoreQueryFilters().CountAsync());

        foreach (var file in files.Take(20)) File.Move(Path.Combine(aside, Path.GetFileName(file)), file);
        var healed = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((50, 30, 30), (healed.TotalFiles, healed.NewFiles, healed.DeletedFiles));
        var live = await db.Songs.Where(s => s.DeletedAtUtc == null).Select(s => s.SourcePath).ToListAsync();
        Assert.Equal(
            Directory.EnumerateFiles(root, "*.mp3", SearchOption.AllDirectories).Order(),
            live.Order());
    }

    [Fact]
    public async Task Index_KeepsTheOwnersRows_WhenOnlyAnotherAccountsFilesAreStillReadable()
    {
        // Another account's files are found but never become the owner's songs, so they must not stand
        // in for the owner's 50 files that went missing.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "downloads")).FullName;
        await using var db = NewContext();
        foreach (var path in WriteTracks(Directory.CreateDirectory(Path.Combine(root, "theirs")).FullName, 50))
            db.Songs.Add(SongAt(path, TestUsers.FriendId));
        foreach (var path in WriteTracks(Directory.CreateDirectory(Path.Combine(root, "mine")).FullName, 50))
            db.Songs.Add(SongAt(path, WellKnownUsers.OwnerId));
        await db.SaveChangesAsync();
        Directory.Delete(Path.Combine(root, "mine"), recursive: true);

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((50, 0), (result.TotalFiles, result.DeletedFiles));
        Assert.Equal(100, await db.Songs.IgnoreQueryFilters().CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_SoftDeletesManyRowsIndexedFromTheMusicVideoDirectory()
    {
        // Rows the scan skips by rule are never found; they must not count as songs the root lost.
        var videos = Directory.CreateDirectory(Path.Combine(tempDir, "videos")).FullName;
        await using var db = NewContext();
        foreach (var i in Enumerable.Range(0, 25))
        {
            var stream = Path.Combine(videos, $"clip-{i:D2}.f140.m4a");
            await File.WriteAllBytesAsync(stream, [1, 2, 3]);
            db.Songs.Add(Seed(stream.Replace('\\', '/')));
        }
        await db.SaveChangesAsync();

        var result = await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(25, result.DeletedFiles);
        Assert.Equal(0, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_SoftDeletesTheOldPaths_WhenTheFilesWereMovedWithinTheRoot()
    {
        // Every old path is missing, but the files are all still there under their new paths.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        var album = Directory.CreateDirectory(Path.Combine(root, "Artist", "Album")).FullName;
        foreach (var file in files) File.Move(file, Path.Combine(album, Path.GetFileName(file)));
        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((50, 50, 50), (result.TotalFiles, result.NewFiles, result.DeletedFiles));
        var live = await db.Songs.Where(s => s.DeletedAtUtc == null).Select(s => s.SourcePath).ToListAsync();
        Assert.Equal(50, live.Count);
        Assert.All(live, path => Assert.StartsWith(album, path));
    }

    [Fact]
    public async Task Index_ReconcilesAMoveOnceTheCopiedFilesSettle()
    {
        // Copying files to a new folder gives them a fresh mtime, so the scan leaves them for a later
        // pass. Until then the root keeps its rows; once they settle, the move reconciles normally.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        foreach (var file in files) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
        await using var db = NewContext();
        await CreateService(db, settleSeconds: 300, sourceDirectory: root).IndexAsync(Guid.NewGuid(), root);

        var album = Directory.CreateDirectory(Path.Combine(root, "Album")).FullName;
        var moved = files.Take(30).Select(file => Path.Combine(album, Path.GetFileName(file))).ToList();
        foreach (var (from, to) in files.Zip(moved))
        {
            File.Move(from, to);
            File.SetLastWriteTimeUtc(to, DateTime.UtcNow);
        }
        var settling = await CreateService(db, settleSeconds: 300, sourceDirectory: root).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((50, 0, 0), (settling.TotalFiles, settling.NewFiles, settling.DeletedFiles));
        Assert.Equal(50, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));

        foreach (var file in moved) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
        var settled = await CreateService(db, settleSeconds: 300, sourceDirectory: root).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal((50, 30, 30), (settled.TotalFiles, settled.NewFiles, settled.DeletedFiles));
        Assert.Equal(50, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_KeepsEveryRow_WhenACopyInProgressElsewhereMatchesTheMissingCount()
    {
        // Files still being written could be a moved folder, or unrelated new music copied in while the
        // owner's songs became unreadable. They must not vouch for the missing songs.
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(Directory.CreateDirectory(Path.Combine(root, "share")).FullName, 50);
        foreach (var file in files) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
        await using var db = NewContext();
        await CreateService(db, settleSeconds: 300, sourceDirectory: root).IndexAsync(Guid.NewGuid(), root);

        Directory.Delete(Path.Combine(root, "share"), recursive: true);
        WriteTracks(Directory.CreateDirectory(Path.Combine(root, "incoming")).FullName, 50);
        var result = await CreateService(db, settleSeconds: 300, sourceDirectory: root).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal(0, result.DeletedFiles);
        Assert.Equal(50, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Fact]
    public async Task Index_ReportsAGuardedRootsFilesAsSkipped()
    {
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        foreach (var file in files.Take(30)) File.Delete(file);
        var tracker = new ScanProgressTracker();
        var scanId = Guid.NewGuid();
        await CreateService(db, progressTracker: tracker).IndexAsync(scanId, root);

        var state = tracker.GetCurrent();
        Assert.NotNull(state);
        Assert.Equal((scanId, true, 20, 20), (state.ScanId, state.IsComplete, state.TotalFiles, state.SkippedFiles));
    }

    [Fact]
    public async Task Index_SoftDeletesAWholeRoot_WhenTheGuardIsTurnedOff()
    {
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "library")).FullName;
        var files = WriteTracks(root, 50);
        await using var db = NewContext();
        await CreateService(db).IndexAsync(Guid.NewGuid(), root);

        foreach (var file in files) File.Delete(file);
        var result = await CreateService(db, maxDeletionPercent: 0).IndexAsync(Guid.NewGuid(), root);

        Assert.Equal(50, result.DeletedFiles);
        Assert.Equal(0, await db.Songs.CountAsync(s => s.DeletedAtUtc == null));
    }

    [Theory]
    [InlineData(100, 75, 25, false)] // exactly the allowed share
    [InlineData(100, 74, 25, true)]
    [InlineData(40, 20, 25, true)] // the floor: a drop of 20 can trip
    [InlineData(30, 11, 25, false)] // below the floor, even emptied by two thirds
    [InlineData(19, 0, 25, false)] // a root smaller than the floor reconciles when it empties
    [InlineData(100, 0, 0, false)] // 0 turns the guard off
    [InlineData(100, 0, 100, false)] // 100 allows every deletion
    [InlineData(50, 60, 25, false)] // a root that grew
    public void RootShrankTooFar_TripsOnlyAboveBothTheFloorAndTheShare(int known, int found, int percent, bool trips)
        => Assert.Equal(trips, IndexService.RootShrankTooFar(known, found, percent));

    private static List<string> WriteTracks(string root, int count)
    {
        var files = Enumerable.Range(0, count).Select(i => Path.Combine(root, $"track-{i:D3}.mp3")).ToList();
        foreach (var file in files) File.WriteAllBytes(file, [1, 2, 3]);
        return files;
    }

    [Fact]
    public async Task Index_KeepsEnrichment_WhenTheFileOnlyLostItsSubSecondMtime()
    {
        // Storage that keeps whole-second modification times (SFTP, some network shares) reads a moved
        // file back with the fraction of a second cut off. The bytes are the same, so the match stays.
        var path = Path.Combine(tempDir, "track.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var truncated = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, truncated);
        await using var db = NewContext();
        db.Songs.Add(Enriched(path, lastModifiedUtc: truncated.AddTicks(7_345_670))); // indexed at :09.734567
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().Include(s => s.ProviderAttempts).SingleAsync();
        AssertStillEnriched(row);
        Assert.Equal((0, 1), (result.ChangedFiles, result.SkippedFiles));
        Assert.Equal(truncated, row.LastModifiedUtc);
    }

    [Fact]
    public async Task Index_KeepsEnrichment_WhenATouchedFileStillHasItsAssetsBytes()
    {
        // A touch, a copy that sets a new mtime, a restore from backup: the mtime moves, the bytes do not.
        byte[] bytes = [1, 2, 3];
        var path = Path.Combine(tempDir, "track.mp3");
        await File.WriteAllBytesAsync(path, bytes);
        var touched = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(6_789_010);
        File.SetLastWriteTimeUtc(path, touched);
        await using var db = NewContext();
        var asset = AssetOf(path, bytes);
        var song = Enriched(path, lastModifiedUtc: touched.AddDays(-30));
        song.AudioAsset = asset;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().Include(s => s.ProviderAttempts).SingleAsync();
        AssertStillEnriched(row);
        Assert.Equal((0, 1), (result.ChangedFiles, result.SkippedFiles));
        Assert.Equal(asset.Id, row.AudioAssetId);
        Assert.Equal(touched, row.LastModifiedUtc);
    }

    public enum ContentChange
    {
        // Same size, new bytes, the mtime moved: the asset's hash tells them apart.
        ReplacedWithSameSize,
        // A different size is a different file whatever the mtime says.
        ResizedWithinTheSameSecond,
        // Rewritten within the second on storage that keeps sub-second mtimes.
        RewrittenWithinTheSameSecond,
        // No hash was recorded for the old bytes, so a moved mtime has to count as a change.
        TouchedWithoutARecordedHash,
        // New bytes whose mtime looks like the indexed one cut to a whole second: the hash still decides.
        ReplacedWithAWholeSecondMtime,
    }

    [Theory]
    [InlineData(ContentChange.ReplacedWithSameSize)]
    [InlineData(ContentChange.ResizedWithinTheSameSecond)]
    [InlineData(ContentChange.RewrittenWithinTheSameSecond)]
    [InlineData(ContentChange.TouchedWithoutARecordedHash)]
    [InlineData(ContentChange.ReplacedWithAWholeSecondMtime)]
    public async Task Index_ResetsEnrichment_WhenTheFileReallyChanged(ContentChange change)
    {
        byte[] indexedBytes = [1, 2, 3];
        var path = Path.Combine(tempDir, "track.mp3");
        await File.WriteAllBytesAsync(path, change switch
        {
            ContentChange.ReplacedWithSameSize or ContentChange.RewrittenWithinTheSameSecond
                or ContentChange.ReplacedWithAWholeSecondMtime => [4, 5, 6],
            ContentChange.ResizedWithinTheSameSecond => [1, 2, 3, 4],
            _ => indexedBytes,
        });
        var second = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var (indexedAt, fileAt) = change switch
        {
            ContentChange.ResizedWithinTheSameSecond or ContentChange.ReplacedWithAWholeSecondMtime
                => (second.AddTicks(7_345_670), second),
            ContentChange.RewrittenWithinTheSameSecond => (second.AddTicks(1_000_000), second.AddTicks(7_345_670)),
            _ => (second.AddDays(-30), second),
        };
        File.SetLastWriteTimeUtc(path, fileAt);
        await using var db = NewContext();
        var song = Enriched(path, lastModifiedUtc: indexedAt);
        if (change != ContentChange.TouchedWithoutARecordedHash)
            song.AudioAsset = AssetOf(path, indexedBytes);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.ChangedFiles);
        var row = await db.Songs.IgnoreQueryFilters().Include(s => s.ProviderAttempts).SingleAsync();
        Assert.Equal(EnrichmentStatus.Pending, row.EnrichmentStatus);
        Assert.Null(row.MusicBrainzReleaseId);
        Assert.Empty(row.ProviderAttempts);
        Assert.Equal(LibraryBuildStatus.Pending, row.LibraryBuildStatus);
        Assert.Null(row.AudioAssetId);
        Assert.Equal(fileAt, row.LastModifiedUtc);
    }

    [Fact]
    public async Task Index_RestampsOneFileAndReindexesAnother_InTheSameScan()
    {
        // The restamped row keeps its fingerprint failure with it: the bytes fpcalc failed on are the same,
        // so the sweep must not retry them as if the file were new.
        var second = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var moved = Path.Combine(tempDir, "moved.mp3");
        var resized = Path.Combine(tempDir, "resized.mp3");
        await File.WriteAllBytesAsync(moved, [1, 2, 3]);
        await File.WriteAllBytesAsync(resized, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(moved, second);
        File.SetLastWriteTimeUtc(resized, second);
        await using var db = NewContext();
        var movedSong = Enriched(moved, lastModifiedUtc: second.AddTicks(7_345_670));
        movedSong.MarkFingerprintFailed("fpcalc failed");
        db.Songs.AddRange(movedSong, Enriched(resized, lastModifiedUtc: second.AddDays(-1)));
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal((0, 1, 1), (result.NewFiles, result.ChangedFiles, result.SkippedFiles));
        var rows = await db.Songs.IgnoreQueryFilters().Include(s => s.ProviderAttempts).ToListAsync();
        var kept = rows.Single(r => r.SourcePath == moved);
        AssertStillEnriched(kept);
        Assert.Equal((second, second), (kept.LastModifiedUtc, kept.FingerprintFailedLastModifiedUtc));
        Assert.Equal(EnrichmentStatus.Pending, rows.Single(r => r.SourcePath == resized).EnrichmentStatus);
    }

    [Fact]
    public async Task Index_ResetsEnrichment_WhenATouchedFileCannotBeHashed()
    {
        if (OperatingSystem.IsWindows())
            return;
        byte[] bytes = [1, 2, 3];
        var path = Path.Combine(tempDir, "locked.mp3");
        await File.WriteAllBytesAsync(path, bytes);
        File.SetLastWriteTimeUtc(path, new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            File.OpenRead(path).Dispose();
            return; // running as root: the file stays readable, so there is nothing to test
        }
        catch (UnauthorizedAccessException)
        {
        }
        await using var db = NewContext();
        var song = Enriched(path, lastModifiedUtc: new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        song.AudioAsset = AssetOf(path, bytes);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.ChangedFiles);
        Assert.Equal(EnrichmentStatus.Pending, (await db.Songs.IgnoreQueryFilters().SingleAsync()).EnrichmentStatus);
    }

    [Theory]
    [InlineData(7_345_670, 0, true)]           // :09.7345670 read back as :09
    [InlineData(7_345_670, 10_000_000, true)]  // ...or rounded up to :10
    [InlineData(0, 10_000_000, false)]         // whole seconds a second apart: a real change
    [InlineData(7_345_670, 20_000_000, false)] // more than a second away
    [InlineData(1_000_000, 7_345_670, false)]  // the file keeps a fraction: not coarse storage
    public void LostSubSecondPrecision_OnlyAcceptsTheIndexedTimeCutToAWholeSecond(long indexedTicks, long fileTicks, bool expected)
    {
        var second = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        Assert.Equal(expected, IndexService.LostSubSecondPrecision(second.AddTicks(indexedTicks), second.AddTicks(fileTicks)));
    }

    /// <summary>A matched, built song indexed from <paramref name="path"/> at <paramref name="lastModifiedUtc"/>.</summary>
    private static SongMetadata Enriched(string path, DateTime lastModifiedUtc)
    {
        var song = SongAt(path, WellKnownUsers.OwnerId);
        song.LastModifiedUtc = lastModifiedUtc;
        song.EnrichmentStatus = EnrichmentStatus.Matched;
        song.MatchedBy = "AcoustID";
        song.MusicBrainzReleaseId = "release-1";
        song.EnrichedAtUtc = DateTime.UtcNow;
        song.LibraryBuildStatus = LibraryBuildStatus.Done;
        song.LibraryBuiltAtUtc = DateTime.UtcNow;
        song.DestinationPath = "/dest/Artist/Album/01 - Track.mp3";
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID, Status = ProviderAttemptStatus.Matched, AttemptedAtUtc = DateTime.UtcNow,
        });
        return song;
    }

    private static void AssertStillEnriched(SongMetadata row)
    {
        Assert.Equal(EnrichmentStatus.Matched, row.EnrichmentStatus);
        Assert.Equal("release-1", row.MusicBrainzReleaseId);
        Assert.Single(row.ProviderAttempts);
        Assert.Equal(LibraryBuildStatus.Done, row.LibraryBuildStatus);
        Assert.Equal("/dest/Artist/Album/01 - Track.mp3", row.DestinationPath);
    }

    private static AudioAsset AssetOf(string path, byte[] bytes) => new()
    {
        Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
        StoragePath = path,
        SizeBytes = bytes.Length,
        Container = "mp3",
        CreatedAtUtc = DateTime.UtcNow,
        LastReferencedAtUtc = DateTime.UtcNow,
    };

    [PostgresFact]
    public async Task Index_OnPostgres_KeepsEnrichmentOfTouchedAndTruncatedFiles()
    {
        byte[] bytes = [1, 2, 3];
        var touchedPath = Path.Combine(tempDir, "touched.mp3");
        var truncatedPath = Path.Combine(tempDir, "truncated.mp3");
        await File.WriteAllBytesAsync(touchedPath, bytes);
        await File.WriteAllBytesAsync(truncatedPath, bytes);
        var second = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(touchedPath, second.AddTicks(6_789_010));
        File.SetLastWriteTimeUtc(truncatedPath, second);

        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var seed = database.NewContext())
        {
            var touched = Enriched(touchedPath, lastModifiedUtc: second.AddDays(-30));
            touched.AudioAsset = AssetOf(touchedPath, bytes);
            seed.Songs.AddRange(touched, Enriched(truncatedPath, lastModifiedUtc: second.AddTicks(7_345_670)));
            await seed.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
            Assert.Equal(0, (await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir)).ChangedFiles);

        await using var reader = database.NewContext();
        var rows = await reader.Songs.IgnoreQueryFilters().Include(s => s.ProviderAttempts).ToListAsync();
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
        {
            AssertStillEnriched(row);
            Assert.Equal(File.GetLastWriteTimeUtc(row.SourcePath), row.LastModifiedUtc);
        }
    }

    private static SongMetadata Seed(string sourcePath) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = sourcePath,
        FileName = Path.GetFileName(sourcePath),
        Extension = Path.GetExtension(sourcePath),
        FileSizeBytes = 3,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task Index_DefersFileStillBeingWritten()
    {
        // A file touched just now looks like a copy in flight — indexing it would read truncated tags
        // and burn an enrichment attempt before the next scan noticed the size changed.
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "copying.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        var result = await CreateService(db, settleSeconds: 300, sourceDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(0, result.NewFiles);
        Assert.Empty(await db.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Index_PicksUpFileOnceItHasSettled()
    {
        var path = Path.Combine(tempDir, "settled.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));

        await using var db = NewContext();
        var result = await CreateService(db, settleSeconds: 300, sourceDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.NewFiles);
        Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Index_DoesNotSoftDeleteExistingRowWhileItsFileIsBeingRewritten()
    {
        // Deferred files must still count as "discovered" — otherwise deletion reconciliation would
        // soft-delete the row for a file that is merely being rewritten in place.
        var path = Path.Combine(tempDir, "rewriting.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));

        await using var db = NewContext();
        await CreateService(db, settleSeconds: 300, sourceDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        // Now it's being rewritten: mtime moves to "just now", so the next scan defers it.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        await CreateService(db, settleSeconds: 300, sourceDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Null(row.DeletedAtUtc);
    }

    [Fact]
    public async Task Index_DoesNotDeferFilesOutsideTheSourceRoot()
    {
        // The download-staging and sync-receive roots are app-managed: a finished download triggers a
        // scan immediately, carrying a one-shot force-cascade flag. Deferring it would consume that
        // flag and strand the freshly acquired track outside the library.
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "justdownloaded.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        var result = await CreateService(db, settleSeconds: 300, sourceDirectory: "/some/other/source")
            .IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.NewFiles);
    }

    [Fact]
    public async Task Index_SettleWindowDisabledByZero()
    {
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "fresh.mp3"), [1, 2, 3]);

        await using var db = NewContext();
        var result = await CreateService(db, settleSeconds: 0, sourceDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.NewFiles);
    }

    [Fact]
    public async Task Index_SkipsTheMusicVideoDirectoryInsideTheDownloadRoot()
    {
        // Regression: a clip fetch that died before its merge left the audio stream
        // (<stem>.f140.m4a) in <DownloadDirectory>/videos, and it was indexed as a song.
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "download.flac"), [1, 2, 3]);
        var videos = Directory.CreateDirectory(Path.Combine(tempDir, "videos")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(videos, "68d594ca9dc540338326056077f69a55.f140.m4a"), [1, 2, 3]);

        await using var db = NewContext();
        var result = await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.TotalFiles);
        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.EndsWith("download.flac", row.SourcePath);
    }

    [Fact]
    public async Task Index_SoftDeletesARowIndexedFromTheMusicVideoDirectory()
    {
        var videos = Directory.CreateDirectory(Path.Combine(tempDir, "videos")).FullName;
        var stream = Path.Combine(videos, "68d594ca9dc540338326056077f69a55.f140.m4a");
        await File.WriteAllBytesAsync(stream, [1, 2, 3]);

        await using var db = NewContext();
        db.Songs.Add(Seed(stream.Replace('\\', '/')));
        await db.SaveChangesAsync();

        await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.NotNull(row.DeletedAtUtc);
    }

    [Theory]
    [InlineData(WishlistItemOrigin.AlbumCompletion, SongAcquisitionIntent.AlbumFill)]
    [InlineData(WishlistItemOrigin.UserRequested, SongAcquisitionIntent.Explicit)]
    [InlineData(WishlistItemOrigin.ArtistMonitor, SongAcquisitionIntent.Explicit)]
    public async Task Index_ADownloadIsSavedLinkedToItsWishlistItem(
        WishlistItemOrigin origin, SongAcquisitionIntent expectedIntent)
    {
        // My tracks decides from the song's intent and its wishlist link. Both must be there in the save
        // that creates the row; a row saved first and linked later is listed as yours until the link lands.
        var path = Path.Combine(tempDir, "download.flac");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        await using var db = NewContext();
        db.WishlistItems.Add(DownloadedItem(path, origin));
        await db.SaveChangesAsync();

        await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(expectedIntent, song.AcquisitionIntent);
        Assert.Equal(song.Id, item.DownloadedSongId);
    }

    [PostgresFact]
    public async Task Index_OnPostgres_SavesADownloadLinkedToItsWishlistItem()
    {
        var path = Path.Combine(tempDir, "fill.flac");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var seed = database.NewContext())
        {
            seed.WishlistItems.Add(DownloadedItem(path, WishlistItemOrigin.AlbumCompletion));
            await seed.SaveChangesAsync();
        }

        await using (var db = database.NewContext())
            await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        await using var reader = database.NewContext();
        var song = await reader.Songs.IgnoreQueryFilters().SingleAsync();
        var item = await reader.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(SongAcquisitionIntent.AlbumFill, song.AcquisitionIntent);
        Assert.Equal(song.Id, item.DownloadedSongId);
    }

    [Fact]
    public async Task Index_LinksADeletedRowThatADownloadBringsBack()
    {
        // Hosted storage names a file by its hash, so a song removed earlier can come back at its old path.
        var path = Path.Combine(tempDir, "same-bytes.flac");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        await using var db = NewContext();
        var removed = Seed(path.Replace('\\', '/'));
        removed.FileSizeBytes = 999;
        removed.DeletedAtUtc = DateTime.UtcNow;
        db.Songs.Add(removed);
        db.WishlistItems.Add(DownloadedItem(path, WishlistItemOrigin.AlbumCompletion));
        await db.SaveChangesAsync();

        await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Null(song.DeletedAtUtc);
        Assert.Equal(SongAcquisitionIntent.AlbumFill, song.AcquisitionIntent);
        Assert.Equal(song.Id, item.DownloadedSongId);
    }

    [Fact]
    public async Task Index_LeavesAnItemLinkedToALiveSongWithThatSong()
    {
        var path = Path.Combine(tempDir, "old-bytes.flac");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);

        var upgradedPath = Path.Combine(tempDir, "upgraded.flac");
        await File.WriteAllBytesAsync(upgradedPath, [1, 2, 3]);

        await using var db = NewContext();
        var upgraded = Seed(upgradedPath.Replace('\\', '/'));
        db.Songs.Add(upgraded);
        await db.SaveChangesAsync();
        var item = DownloadedItem(path, WishlistItemOrigin.UserRequested);
        item.DownloadedSongId = upgraded.Id;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(upgraded.Id, (await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).DownloadedSongId);
    }

    [Fact]
    public async Task Index_TakesADownloadNoItemClaims()
    {
        await File.WriteAllBytesAsync(Path.Combine(tempDir, "dropped.flac"), [1, 2, 3]);

        await using var db = NewContext();
        var result = await CreateService(db, downloadDirectory: tempDir).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.NewFiles);
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(SongAcquisitionIntent.Explicit, song.AcquisitionIntent);
    }

    [Fact]
    public async Task Index_PromotesTheVideoDownloadedWithTheTrack()
    {
        var path = Path.Combine(tempDir, "download.flac");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var videoPath = Path.Combine(tempDir, "clip.mp4");
        await File.WriteAllBytesAsync(videoPath, [1, 2, 3]);

        await using var db = NewContext();
        var item = DownloadedItem(path, WishlistItemOrigin.UserRequested);
        item.DownloadedVideoFilePath = videoPath;
        item.DownloadedVideoYouTubeId = "vid-1";
        item.DownloadedVideoIsSameSource = true;
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var channel = new MusicVideoChannel();
        await CreateService(db, downloadDirectory: tempDir, videoChannel: channel).IndexAsync(Guid.NewGuid(), tempDir);

        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        var video = await db.SongMusicVideos.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(song.Id, video.SongId);
        Assert.Equal(MusicVideoSyncSource.SameSource, video.SyncSource);
        Assert.True(channel.Reader.TryRead(out var work));
        Assert.Equal(new MusicVideoWorkItem(song.Id, MusicVideoWorkKind.Align), work);
    }

    private static WishlistItem DownloadedItem(string path, WishlistItemOrigin origin) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        Origin = origin,
        Title = "Title",
        Artist = "Artist",
        Album = "Album",
        DurationMs = 200_000,
        Status = WishlistItemStatus.Downloaded,
        DownloadedFilePath = path.Replace('\\', '/'),
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    [Theory]
    [InlineData("/data/downloads/", "/data/downloads", "", "/data/downloads/videos/")]      // the default
    [InlineData("/data/downloads/", "/data/downloads", "/data/downloads/clips", "/data/downloads/clips/")]
    [InlineData("/data/downloads/", "/data/downloads", "/data/videos", null)]              // not under this root
    [InlineData("/data/downloads/", "/data/downloads", "/data/downloads", null)]           // the root itself
    [InlineData("/data/downloads/", "/data/downloads", "/data/downloads-videos", null)]    // sibling sharing a prefix
    [InlineData("/root/music/", "", "", null)]                                             // downloads off
    public void NestedVideoDirectoryPrefix_OnlyForADirectoryStrictlyBelowTheRoot(
        string rootPrefix, string downloadDirectory, string musicVideoDirectory, string? expected)
    {
        var opts = new MusicEnricherOptions
        {
            SourceDirectory = "/root/music",
            DestinationDirectory = "/dest",
            DownloadDirectory = downloadDirectory,
            MusicVideoDirectory = musicVideoDirectory,
        };

        Assert.Equal(expected, IndexService.NestedVideoDirectoryPrefix(rootPrefix, opts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Index_LeavesAFileThatIsAnotherAccountsSong_EvenOneTheyRemoved(bool removed)
    {
        var path = Path.Combine(tempDir, "theirs.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await using var db = NewContext();
        db.Songs.Add(SongAt(path, TestUsers.FriendId, removed));
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        // Still discovered, so nothing at that path is taken for deleted; not new, so no fingerprint run starts.
        Assert.Equal((1, 0, 0), (result.TotalFiles, result.NewFiles, result.DeletedFiles));
        var row = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal((TestUsers.FriendId, removed), (row.OwnerUserId, row.DeletedAtUtc is not null));
    }

    [Fact]
    public async Task Index_DecidesWhoseFileItIsWhenItWrites_NotWhenItFoundTheFile()
    {
        // The download worker stores a file and saves its owner's row under one claim. A scan that found
        // the file in between has to see that row when it comes to write.
        var path = Path.Combine(tempDir, "racing.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using var db = new MusicHoarderDbContext(options);
        var scanner = new SavingScanner(async () =>
        {
            await using var worker = new MusicHoarderDbContext(options);
            worker.Songs.Add(SongAt(path, TestUsers.FriendId));
            await worker.SaveChangesAsync();
        });

        await CreateService(db, scanner: scanner).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(TestUsers.FriendId, (await db.Songs.IgnoreQueryFilters().SingleAsync()).OwnerUserId);
    }

    [Theory]
    [InlineData("wishlist")]
    [InlineData("upgrade")]
    [InlineData("demo")]
    public async Task Index_StillAddsTheLibraryOwnersSong_WhenTheFileIsTheirsToo(string reason)
    {
        var path = Path.Combine(tempDir, "shared.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await using var db = NewContext();
        switch (reason)
        {
            case "wishlist":
                db.Songs.Add(SongAt(path, TestUsers.FriendId));
                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    Title = "Shared",
                    Artist = "Artist",
                    Status = WishlistItemStatus.Downloaded,
                    DownloadedFilePath = path,
                });
                break;
            case "upgrade":
                db.Songs.Add(SongAt(path, TestUsers.FriendId));
                db.UpgradeRequests.Add(new UpgradeRequest
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SongId = 999,
                    Status = UpgradeRequestStatus.AwaitingIngest,
                    DownloadedFilePath = path,
                });
                break;
            default:
                db.Songs.Add(SongAt(path, WellKnownUsers.DemoId));
                break;
        }
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(1, result.NewFiles);
        Assert.Single(await db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == WellKnownUsers.OwnerId).ToListAsync());
        Assert.Equal(2, await db.Songs.IgnoreQueryFilters().CountAsync());
    }

    [Theory]
    [InlineData("linked download")]
    [InlineData("completed upgrade")]
    [InlineData("failed upgrade")]
    public async Task Index_LeavesAnotherAccountsFile_OnceTheLibraryOwnersOwnFetchOfItIsNoLongerWaiting(string reason)
    {
        var path = Path.Combine(tempDir, "shared.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await using var db = NewContext();
        db.Songs.Add(SongAt(path, TestUsers.FriendId));
        if (reason == "linked download")
        {
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                Title = "Shared",
                Artist = "Artist",
                Status = WishlistItemStatus.Downloaded,
                DownloadedFilePath = path,
                DownloadedSongId = 999,
            });
        }
        else
        {
            db.UpgradeRequests.Add(new UpgradeRequest
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SongId = 999,
                Status = reason == "completed upgrade" ? UpgradeRequestStatus.Completed : UpgradeRequestStatus.Failed,
                DownloadedFilePath = path,
            });
        }
        await db.SaveChangesAsync();

        var result = await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal(0, result.NewFiles);
        Assert.Equal(TestUsers.FriendId, (await db.Songs.IgnoreQueryFilters().SingleAsync()).OwnerUserId);
    }

    [Fact]
    public async Task Index_DoesNotBringBackTheLibraryOwnersRemovedSong_ForAFileAnotherAccountHolds()
    {
        var path = Path.Combine(tempDir, "kept-for-them.mp3");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await using var db = NewContext();
        db.Songs.AddRange(SongAt(path, TestUsers.FriendId), SongAt(path, WellKnownUsers.OwnerId, removed: true));
        await db.SaveChangesAsync();

        await CreateService(db).IndexAsync(Guid.NewGuid(), tempDir);

        var mine = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.OwnerUserId == WellKnownUsers.OwnerId);
        Assert.NotNull(mine.DeletedAtUtc);
    }

    [Theory]
    [InlineData(StorageMode.Hosted, new[] { "recorded" })]
    [InlineData(StorageMode.Folders, new[] { "orphan", "recorded" })]
    public async Task Index_InHostedStorage_TakesAContentStoreFileOnlyOnceItsAssetIsRecorded(StorageMode mode, string[] indexed)
    {
        var shard = Directory.CreateDirectory(Path.Combine(tempDir, "content", "ab", "cd")).FullName;
        var orphan = Path.Combine(shard, $"{new string('a', 64)}.mp3");
        var recorded = Path.Combine(shard, $"{new string('b', 64)}.mp3");
        await File.WriteAllBytesAsync(orphan, [1, 2, 3]);
        await File.WriteAllBytesAsync(recorded, [4, 5, 6]);
        await using var db = NewContext();
        db.AudioAssets.Add(new AudioAsset { Sha256 = new string('b', 64), StoragePath = recorded, SizeBytes = 3, Container = "mp3" });
        await db.SaveChangesAsync();

        var result = await CreateService(db, downloadDirectory: tempDir, storageMode: mode).IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal((2, indexed.Length), (result.TotalFiles, result.NewFiles));
        var paths = await db.Songs.IgnoreQueryFilters().Select(s => s.SourcePath).ToListAsync();
        Assert.Equal(indexed.Select(name => name == "orphan" ? orphan : recorded), paths.Order());
    }

    [Fact]
    public async Task Index_InHostedStorage_LeavesAContentStoreFileWhoseOnlyAssetWasPurged()
    {
        // A download of bytes whose asset was purged moves its file back into the store and revives the
        // asset in the save that records whose it is. Until that save, the file is nobody's.
        var shard = Directory.CreateDirectory(Path.Combine(tempDir, "content", "cc", "dd")).FullName;
        var stored = Path.Combine(shard, $"{new string('c', 64)}.mp3");
        await File.WriteAllBytesAsync(stored, [1, 2, 3]);
        await using var db = NewContext();
        db.AudioAssets.Add(new AudioAsset
        {
            Sha256 = new string('c', 64), StoragePath = stored, SizeBytes = 3, Container = "mp3", PurgedAtUtc = DateTime.UtcNow,
        });
        db.Songs.Add(SongAt(stored, WellKnownUsers.OwnerId, removed: true));
        await db.SaveChangesAsync();

        var result = await CreateService(db, downloadDirectory: tempDir, storageMode: StorageMode.Hosted)
            .IndexAsync(Guid.NewGuid(), tempDir);

        Assert.Equal((1, 0), (result.TotalFiles, result.NewFiles));
        Assert.NotNull((await db.Songs.IgnoreQueryFilters().SingleAsync()).DeletedAtUtc);
    }

    private static SongMetadata SongAt(string path, Guid owner, bool removed = false) => new()
    {
        OwnerUserId = owner,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = Path.GetExtension(path),
        FileSizeBytes = 3,
        LastModifiedUtc = File.GetLastWriteTimeUtc(path),
        IndexedAtUtc = DateTime.UtcNow,
        DeletedAtUtc = removed ? DateTime.UtcNow : null,
    };

    [Fact]
    public async Task Index_FailsWithTheWritersError_WhenABatchSaveThrows_InsteadOfHanging()
    {
        // More files than the channel holds (DbBatchSize * 2), so once the single writer stops reading
        // the producers fill the channel and would wait on it for good.
        for (var i = 0; i < 40; i++)
            await File.WriteAllBytesAsync(Path.Combine(tempDir, $"track{i:D2}.mp3"), [1, 2, 3]);

        await using var db = NewContext(new FailingSave());
        using var cts = new CancellationTokenSource();
        var tracker = new ScanProgressTracker();
        var index = CreateService(db, dbBatchSize: 2, progressTracker: tracker)
            .IndexAsync(Guid.NewGuid(), tempDir, cancellationToken: cts.Token);

        try
        {
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => index.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(FailingSave.Message, error.Message);
            // The dashboard reads an incomplete tracker as a scan still running.
            Assert.True(tracker.GetCurrent()?.IsComplete);
        }
        finally
        {
            // Releases a hung pipeline and lets it unwind before the context and files are disposed.
            await cts.CancelAsync();
            await ((Task)index).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private sealed class FailingSave : SaveChangesInterceptor
    {
        public const string Message = "batch save failed";

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
            => throw new DbUpdateException(Message);
    }

    /// <summary>Runs <paramref name="whileScanning"/> after the file was found and before its row is written.</summary>
    private sealed class SavingScanner(Func<Task> whileScanning) : IFileScanner
    {
        public async Task<SongMetadata?> ScanFileAsync(string filePath, bool tagsOnly = false, CancellationToken ct = default)
        {
            await whileScanning();
            return await new StubFileScanner().ScanFileAsync(filePath, tagsOnly, ct);
        }
    }

    // settleSeconds defaults to 0 (guard off) because these tests write a file and index it in the
    // same breath; the settle window is exercised explicitly by the tests that pass a value. It only
    // applies to the configured source root, so those tests also point sourceDirectory at the temp dir.
    private static IndexService CreateService(
        MusicHoarderDbContext db, int settleSeconds = 0, string sourceDirectory = "/source",
        string downloadDirectory = "", MusicVideoChannel? videoChannel = null, IFileScanner? scanner = null,
        StorageMode storageMode = StorageMode.Folders, int? maxDeletionPercent = null, int dbBatchSize = 100,
        ScanProgressTracker? progressTracker = null) => new(
        scanner ?? new StubFileScanner(),
        db,
        progressTracker ?? new ScanProgressTracker(),
        new StubOwnerLookup(),
        new CoverArtResolver(new FileSystem(), new NoPictureReader()),
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = sourceDirectory,
            DestinationDirectory = "/dest",
            DownloadDirectory = downloadDirectory,
            ScanSettleSeconds = settleSeconds,
            StorageMode = storageMode,
            ScanMaxDeletionPercent = maxDeletionPercent ?? new MusicEnricherOptions().ScanMaxDeletionPercent,
            DbBatchSize = dbBatchSize,
        }),
        videoChannel ?? new MusicVideoChannel(),
        NullLogger<IndexService>.Instance);

    private static MusicHoarderDbContext NewContext(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(interceptors)
            .Options;
        return new MusicHoarderDbContext(options);
    }

    // Returns metadata as the real scanner would for an untagged file with no embedded art.
    private sealed class StubFileScanner : IFileScanner
    {
        public Task<SongMetadata?> ScanFileAsync(string filePath, bool tagsOnly = false, CancellationToken ct = default)
        {
            var lastModified = File.GetLastWriteTimeUtc(filePath);
            var indexedAt = DateTime.UtcNow;
            return Task.FromResult<SongMetadata?>(new SongMetadata
            {
                SourcePath = filePath,
                FileName = Path.GetFileName(filePath),
                Extension = Path.GetExtension(filePath),
                FileSizeBytes = 3,
                LastModifiedUtc = lastModified,
                IndexedAtUtc = indexedAt,
                AcquiredAtUtc = SongMetadata.SeedAcquiredAt(lastModified, indexedAt),
                HasCoverArt = false,
            });
        }
    }

    private sealed class StubOwnerLookup : IOwnerLookupService
    {
        public Guid OwnerUserId { get; } = WellKnownUsers.OwnerId;
    }

    private sealed class NoPictureReader : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string filePath) => null;
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
    }
}
