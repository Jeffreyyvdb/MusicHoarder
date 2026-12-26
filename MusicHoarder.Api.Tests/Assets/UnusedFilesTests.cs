using System.Data.Common;
using System.Diagnostics;
using System.IO.Abstractions;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Download;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Artwork;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Assets;

/// <summary>
/// The Unused files listing and deletion. The listing is SQL and the deletion races every linker, so all of
/// it runs on Postgres and real files.
/// </summary>
public sealed class UnusedFilesTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly DateTime Long = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-unused-{Guid.NewGuid():N}");
    private PostgresTestDatabase _database = null!;

    private string Source => Path.Combine(_root, "source");
    private string Downloads => Path.Combine(_root, "downloads");
    private string Destination => Path.Combine(_root, "dest");

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.ServerConnectionString))
            return;
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Downloads);
        Directory.CreateDirectory(Destination);
        _database = await PostgresTestDatabase.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [PostgresFact]
    public async Task Lists_only_the_files_no_live_row_or_pending_download_uses()
    {
        await using var db = _database.NewContext();
        var played = Long.AddDays(30);

        var bySource = Asset(db, Stored("by-source"));
        Song(db, bySource.StoragePath);
        var byLink = Asset(db, Stored("by-link"));
        Song(db, Elsewhere("by-link")).AudioAsset = byLink;
        var byCopy = Asset(db, Stored("by-destination"));
        Song(db, Elsewhere("by-destination")).DestinationPath = byCopy.StoragePath;
        var released = Asset(db, Stored("released"));
        var releasedSong = Song(db, Elsewhere("released"));
        releasedSong.PreviousDestinationPath = released.StoragePath;
        releasedSong.SourceReleasedAtUtc = Long;

        var downloading = Asset(db, Stored("downloading"));
        Item(db, "a", WishlistItemStatus.Downloading, downloading.StoragePath);
        var awaitingScan = Asset(db, Stored("awaiting-scan"));
        Item(db, "b", WishlistItemStatus.Downloaded, awaitingScan.StoragePath);
        var upgrade = Asset(db, Stored("upgrade"));
        var upgraded = Song(db, Elsewhere("upgraded"));
        var request = new UpgradeRequest { Song = upgraded, OwnerUserId = Owner, CreatedAtUtc = Long, UpdatedAtUtc = Long };
        request.MarkAwaitingIngest(upgrade.StoragePath);
        db.UpgradeRequests.Add(request);

        // Registered in the download folder, with the content-store copy a second account plays.
        var copied = Asset(db, Path.Combine(Downloads, "copied.flac"));
        Song(db, Registry().ContentPath(copied.Sha256, copied.Container));

        var sharedAsset = Asset(db, Stored("shared"));
        Song(db, sharedAsset.StoragePath, deleted: true).AudioAsset = sharedAsset;
        Song(db, Elsewhere("shared-live")).AudioAsset = sharedAsset;

        Asset(db, Path.Combine(Source, "mine.flac"));
        Asset(db, Path.Combine(Destination, "library.flac"));
        var purged = Asset(db, Stored("purged"));
        purged.PurgedAtUtc = Long;
        File.Delete(purged.StoragePath);

        var removed = Asset(db, Stored("removed", length: 30));
        var removedSong = Song(db, removed.StoragePath, deleted: true);
        removedSong.Title = "Gone";
        removedSong.LastPlayedAtUtc = played;
        var orphan = Asset(db, Stored("orphan", length: 20));
        await db.SaveChangesAsync();

        var page = await Unused(db).ListAsync(UnusedFileSort.Size, descending: true, 0, 10, default);

        Assert.Equal([removed.Id, orphan.Id], page.Files.Select(f => f.Id));
        Assert.Equal(2, page.Total);
        Assert.Equal(50, page.TotalBytes);
        var first = page.Files[0];
        Assert.Equal(("Gone", "Artist", 30L, played), (first.Title, first.Artist, first.SizeBytes, first.LastUsedAtUtc));
        Assert.False(string.IsNullOrEmpty(first.LastOwner));
        Assert.Null(page.Files[1].LastOwner);
        Assert.Equal(Long, page.Files[1].LastUsedAtUtc);

        var second = await Unused(db).ListAsync(UnusedFileSort.LastUsed, descending: true, 1, 1, default);
        Assert.Equal(orphan.Id, Assert.Single(second.Files).Id);
        Assert.Equal(2, second.Total);
    }

    [PostgresFact]
    public async Task A_deleted_files_row_stays_marked_and_the_same_bytes_revive_it()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        await db.SaveChangesAsync();
        var path = asset.StoragePath;
        var bytes = await File.ReadAllBytesAsync(path);

        var result = await Unused(db).DeleteAsync([Audio(asset)], default);

        Assert.Equal(new UnusedFileDeletion(1, bytes.Length, 0, 0), result);
        Assert.False(File.Exists(path));
        Assert.NotNull((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);

        var staged = Path.Combine(Downloads, "again.flac");
        await File.WriteAllBytesAsync(staged, bytes);
        var registry = Registry();
        var (stored, revived, _) = await registry.StoreDownloadAsync(db, (await registry.ReadAsync(staged, default))!, default);
        await db.SaveChangesAsync();
        DownloadPublication.Publish(stored);

        Assert.Equal(asset.Id, revived.Id);
        Assert.Null((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
        Assert.True(File.Exists(stored));
    }

    [PostgresFact]
    public async Task A_file_a_song_started_to_use_since_the_listing_is_kept()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        await db.SaveChangesAsync();
        Assert.Single((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);

        Task<UnusedFileDeletion> deletion;
        using (await AudioAssetRegistry.ClaimAsync(default))
        {
            deletion = Task.Run(async () =>
            {
                await using var context = _database.NewContext();
                return await Unused(context).DeleteAsync([Audio(asset)], default);
            });
            // The linker holds the claim: the deletion cannot have looked yet.
            await Task.Delay(200);
            Assert.False(deletion.IsCompleted);
            Song(db, asset.StoragePath).AudioAsset = asset;
            await db.SaveChangesAsync();
        }

        Assert.Equal(new UnusedFileDeletion(0, 0, 1, 0), await deletion);
        Assert.True(File.Exists(asset.StoragePath));
        Assert.Null((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
    }

    [PostgresFact]
    public async Task A_delete_that_fails_changes_nothing()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;
        await using var db = _database.NewContext();
        var path = Path.Combine(Downloads, "locked", "song.flac");
        var asset = Asset(db, path);
        AudioAssetRegistry.MarkLeft(asset, path, returnsOnPurge: true);
        await db.SaveChangesAsync();
        var folder = Path.GetDirectoryName(path)!;

        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(new UnusedFileDeletion(0, 0, 0, 1), await Unused(db).DeleteAsync([Audio(asset)], default));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var kept = await db.AudioAssets.AsNoTracking().SingleAsync();
        Assert.Null(kept.PurgedAtUtc);
        Assert.Equal([asset.StoragePath], kept.LeftPaths);
        Assert.Equal([asset.StoragePath], kept.OwnerLeftPaths);
    }

    [PostgresFact]
    public async Task A_file_outside_the_managed_folders_is_never_deleted()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Path.Combine(Source, "mine.flac"));
        await db.SaveChangesAsync();

        Assert.Equal(new UnusedFileDeletion(0, 0, 0, 1), await Unused(db).DeleteAsync([Audio(asset)], default));
        Assert.True(File.Exists(asset.StoragePath));
    }

    [PostgresFact]
    public async Task A_removed_songs_video_is_listed_and_purged_and_a_live_songs_is_not()
    {
        await using var db = _database.NewContext();
        var dead = Video(db, Song(db, Elsewhere("dead"), deleted: true), "dead", length: 40);
        var live = Video(db, Song(db, Elsewhere("live")), "live", length: 40);
        var thumbnail = Path.ChangeExtension(dead.FilePath!, ".jpg");
        await File.WriteAllBytesAsync(thumbnail, new byte[2]);
        await db.SaveChangesAsync();
        var path = dead.FilePath!;

        var listed = Assert.Single((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);
        Assert.Equal((UnusedFileKind.Video, dead.Id, 40L), (listed.Kind, listed.Id, listed.SizeBytes));

        var result = await Unused(db).DeleteAsync(
            [Clip(dead), Clip(live)], default);

        Assert.Equal(new UnusedFileDeletion(1, 42, 1, 0), result);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(thumbnail));
        Assert.True(File.Exists(live.FilePath));
        var row = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking().SingleAsync(v => v.Id == dead.Id);
        Assert.NotNull(row.PurgedAtUtc);
        Assert.Null(row.FilePath);
        Assert.Empty((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);

        // A purged row does not stand in the way of a new pick for the song.
        var picked = await MusicVideoFetchQueue.TryPickAsync(db, new MusicVideoChannel(), row.SongId, "abc", default);
        Assert.Equal((dead.Id, (DateTime?)null, MusicVideoStatus.Fetching), (picked!.Id, picked.PurgedAtUtc, picked.Status));
    }

    /// <summary>A second API process does not share the claim: its song is saved right after the marks.</summary>
    [PostgresFact]
    public async Task A_file_another_process_starts_to_use_before_the_delete_is_kept()
    {
        await using var seed = _database.NewContext();
        var asset = Asset(seed, Stored("song"));
        var video = Video(seed, Song(seed, Elsewhere("dead"), deleted: true), "dead", length: 4);
        await seed.SaveChangesAsync();
        var marked = 0;
        await using var db = _database.NewContext(null, new AfterFirstSave(async () =>
        {
            await using var other = _database.NewContext();
            marked = await other.AudioAssets.CountAsync(a => a.PurgedAtUtc != null)
                + await other.SongMusicVideos.IgnoreQueryFilters().CountAsync(v => v.PurgedAtUtc != null);
            Song(other, asset.StoragePath);
            (await other.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == video.SongId)).DeletedAtUtc = null;
            await other.SaveChangesAsync();
        }));

        var result = await Unused(db).DeleteAsync([Audio(asset), Clip(video)], default);

        Assert.Equal(2, marked);
        Assert.Equal(new UnusedFileDeletion(0, 0, 2, 0), result);
        Assert.True(File.Exists(asset.StoragePath));
        Assert.True(File.Exists(video.FilePath));
        Assert.Null((await seed.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
        var kept = await seed.SongMusicVideos.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal((null, video.FilePath, MusicVideoStatus.Ready), (kept.PurgedAtUtc, kept.FilePath, kept.Status));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scan_that_read_a_file_before_its_deletion_makes_no_song_of_it(bool removedBefore)
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        var kept = Asset(db, Stored("kept"));
        if (removedBefore)
            Song(db, asset.StoragePath, deleted: true);
        await db.SaveChangesAsync();
        var scanner = new DeletesAfterReading(asset.StoragePath, async () =>
        {
            await using var other = _database.NewContext();
            Assert.Equal(1, (await Unused(other).DeleteAsync([Audio(asset)], default)).Deleted);
        });

        await Index(db, scanner).IndexAsync(Guid.NewGuid(), Downloads);

        Assert.True(scanner.Deleted);
        var live = await db.Songs.IgnoreQueryFilters().AsNoTracking().Where(s => s.DeletedAtUtc == null).ToListAsync();
        Assert.Equal(kept.StoragePath, Assert.Single(live).SourcePath);
    }

    [PostgresFact]
    public async Task A_file_put_back_after_its_deletion_becomes_a_song_again()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Path.Combine(Downloads, "back.flac"));
        await db.SaveChangesAsync();
        Assert.Equal(1, (await Unused(db).DeleteAsync([Audio(asset)], default)).Deleted);
        Write(asset.StoragePath, new byte[3]);

        await Index(db, new DeletesAfterReading("", () => Task.CompletedTask)).IndexAsync(Guid.NewGuid(), Downloads);

        Assert.Equal(asset.StoragePath, (await db.Songs.IgnoreQueryFilters().SingleAsync()).SourcePath);
    }

    [PostgresFact]
    public async Task A_live_song_saved_with_the_other_kind_of_slash_keeps_its_file()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        Song(db, asset.StoragePath.Replace('/', '\\'));
        await db.SaveChangesAsync();

        Assert.Empty((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);
        Assert.Equal(new UnusedFileDeletion(0, 0, 1, 0), await Unused(db).DeleteAsync([Audio(asset)], default));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removed_download_is_listed_after_its_request_lost_the_link(bool libraryOwner)
    {
        await using var db = _database.NewContext();
        var owner = libraryOwner ? Owner : await MemberAsync(db);
        var asset = Asset(db, Stored("song"));
        var song = Song(db, asset.StoragePath, owner: owner);
        var video = Video(db, song, "clip", length: 4);
        Item(db, "a", WishlistItemStatus.Downloaded, asset.StoragePath, video.FilePath, song);
        await db.SaveChangesAsync();
        song.SoftDelete();
        if (!libraryOwner)
            // Another account has had the same bytes since.
            asset.LastReferencedAtUtc = song.DeletedAtUtc!.Value.AddMinutes(1);
        await db.SaveChangesAsync();

        await Processor().LinkDownloadedItemsAsync(db, owner, default);

        Assert.Null((await db.WishlistItems.IgnoreQueryFilters().AsNoTracking().SingleAsync()).DownloadedSongId);
        Assert.Equal(2, (await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Total);
        var result = await Unused(db).DeleteAsync([Audio(asset), Clip(video)], default);
        Assert.Equal((2, 0), (result.Deleted, result.InUse));
    }

    [PostgresFact]
    public async Task A_removed_song_downloaded_again_keeps_its_files_until_the_scan()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("song"));
        var removed = Song(db, asset.StoragePath, deleted: true);
        var video = Video(db, removed, "clip", length: 4);
        Item(db, "a", WishlistItemStatus.Downloaded, asset.StoragePath, video.FilePath);
        asset.LastReferencedAtUtc = removed.DeletedAtUtc!.Value.AddMinutes(1);
        await db.SaveChangesAsync();

        Assert.Equal(0, (await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Total);
        var result = await Unused(db).DeleteAsync([Audio(asset), Clip(video)], default);
        Assert.Equal((0, 2), (result.Deleted, result.InUse));
    }

    [PostgresFact]
    public async Task A_video_two_removed_songs_share_is_listed_once_and_purged_for_both()
    {
        await using var db = _database.NewContext();
        var first = Video(db, Song(db, Elsewhere("one"), deleted: true), "shared", length: 4);
        Video(db, Song(db, Elsewhere("two"), deleted: true), "shared", length: 4);
        Video(db, Song(db, Elsewhere("gone"), deleted: true), "gone", length: 4);
        await db.SaveChangesAsync();
        File.Delete(Path.Combine(Downloads, "videos", "gone.mp4"));

        var page = await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default);

        Assert.Equal((2, 2, 4L), (page.Files.Count, page.Total, page.TotalBytes));
        Assert.Equal([4L, 0L], page.Files.Select(f => f.SizeBytes));
        Assert.Equal(1, (await Unused(db).DeleteAsync([new(UnusedFileKind.Video, page.Files[0].Id, page.Files[0].FileName)], default)).Deleted);
        Assert.Equal(2, await db.SongMusicVideos.IgnoreQueryFilters().CountAsync(v => v.PurgedAtUtc != null && v.FilePath == null));
    }

    /// <summary>The row of a removed song can get another clip between the listing and the deletion.</summary>
    [PostgresFact]
    public async Task A_selection_of_a_clip_does_not_delete_the_one_that_replaced_it()
    {
        await using var db = _database.NewContext();
        var video = Video(db, Song(db, Elsewhere("dead"), deleted: true), "first", length: 4);
        await db.SaveChangesAsync();
        var shown = Clip(video);
        video.FilePath = Path.Combine(Downloads, "videos", "second.mp4");
        Write(video.FilePath, new byte[5]);
        await db.SaveChangesAsync();

        Assert.Equal(new UnusedFileDeletion(0, 0, 0, 1), await Unused(db).DeleteAsync([shown], default));

        Assert.True(File.Exists(video.FilePath));
        Assert.Equal(new UnusedFileDeletion(1, 5, 0, 0), await Unused(db).DeleteAsync([Clip(video)], default));
    }

    [PostgresFact]
    public async Task A_file_left_by_a_deletion_that_stopped_halfway_is_listed_again()
    {
        await using var seed = _database.NewContext();
        var gone = Asset(seed, Stored("gone"));
        var replaced = Asset(seed, Path.Combine(Downloads, "replaced.flac"));
        var asset = Asset(seed, Stored("song"));
        await seed.SaveChangesAsync();
        await Unused(seed).DeleteAsync([Audio(gone), Audio(replaced)], default);
        Write(replaced.StoragePath, new byte[3]);
        await using (var stopped = _database.NewContext(null, new AfterFirstSave(() => throw new IOException("The connection is gone."))))
            await Assert.ThrowsAsync<IOException>(() => Unused(stopped).DeleteAsync([Audio(asset)], default));
        await using var db = _database.NewContext();
        Assert.Equal(3, await db.AudioAssets.CountAsync(a => a.PurgedAtUtc != null));
        // Another process may still be at it.
        Assert.Empty((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);
        var earlier = DateTime.UtcNow - UnusedFiles.StoppedDeletionAge - TimeSpan.FromMinutes(1);
        await db.AudioAssets.ExecuteUpdateAsync(a => a.SetProperty(x => x.PurgedAtUtc, earlier));

        var listed = Assert.Single((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);

        Assert.Equal(asset.Id, listed.Id);
        Assert.True(File.Exists(asset.StoragePath));
        Assert.Equal(1, (await Unused(db).DeleteAsync([Audio(asset)], default)).Deleted);
        Assert.False(File.Exists(asset.StoragePath));
    }

    [PostgresFact]
    public async Task A_video_being_fetched_again_is_neither_listed_nor_deleted()
    {
        await using var db = _database.NewContext();
        var video = Video(db, Song(db, Elsewhere("dead"), deleted: true), "dead", length: 4);
        video.Status = MusicVideoStatus.Fetching;
        await db.SaveChangesAsync();

        Assert.Empty((await Unused(db).ListAsync(UnusedFileSort.Size, true, 0, 10, default)).Files);
        Assert.Equal(new UnusedFileDeletion(0, 0, 1, 0),
            await Unused(db).DeleteAsync([Clip(video)], default));
        Assert.True(File.Exists(video.FilePath));
    }

    [PostgresFact]
    public async Task A_fetch_that_finishes_after_the_purge_leaves_a_working_video()
    {
        await using var db = _database.NewContext();
        var video = Video(db, Song(db, Elsewhere("live")), "live", length: 4);
        await db.SaveChangesAsync();
        var path = video.FilePath!;
        // The same path as before, so nothing but the purge changed the row's file.
        var downloader = new FakeMusicVideoDownloader
        {
            OnDownload = _ =>
            {
                using var other = _database.NewContext();
                other.SongMusicVideos.IgnoreQueryFilters().Single().MarkPurged(Long);
                other.SaveChanges();
                return MusicVideoDownloadResult.Ok(path, null, 10);
            },
        };
        var worker = new MusicVideoBackgroundService(
            null!, new MusicVideoChannel(), downloader, new NoMatte(), null!, NullLogger<MusicVideoBackgroundService>.Instance);

        await worker.ProcessAsync(
            db, new MusicVideoAlignmentService(null!, Options(), NullLogger<MusicVideoAlignmentService>.Instance),
            new MusicVideoWorkItem(video.SongId, MusicVideoWorkKind.Fetch), default);

        var row = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal((null, path, MusicVideoStatus.Ready), (row.PurgedAtUtc, row.FilePath, row.Status));
    }

    [PostgresFact]
    public async Task The_library_shows_no_video_for_a_row_marked_purged()
    {
        await using var db = _database.NewContext();
        Video(db, Song(db, Elsewhere("live")), "live", length: 4).PurgedAtUtc = Long;
        await db.SaveChangesAsync();

        var library = await OwnLibrary.ReadAsync(db, db.Songs.IgnoreQueryFilters().AsNoTracking(), null, default);

        Assert.False(Assert.Single(library.Songs).Columns.HasMusicVideo);
    }

    [PostgresFact]
    public async Task Listing_with_thousands_of_confirmed_purged_assets_does_no_disk_checks_and_runs_one_listing_query()
    {
        var earlier = DateTime.UtcNow - UnusedFiles.StoppedDeletionAge - TimeSpan.FromHours(1);
        var store = Options().Value.ResolvedContentStoreDirectory!;
        await using (var seed = _database.NewContext())
        {
            var purged = new List<AudioAsset>(2000);
            for (var i = 0; i < 2000; i++)
            {
                var sha = $"{i:x64}";
                purged.Add(new AudioAsset
                {
                    Sha256 = sha,
                    StoragePath = $"{IndexService.NormalizeRootPrefix(store)}{sha[..2]}/{sha[2..4]}/{sha}.flac",
                    SizeBytes = 1000 + i,
                    Container = "flac",
                    CreatedAtUtc = Long,
                    LastReferencedAtUtc = Long,
                    PurgedAtUtc = earlier,
                    PurgeConfirmedAtUtc = earlier,
                });
            }
            seed.AudioAssets.AddRange(purged);
            Asset(seed, Stored("active-a", length: 30));
            Asset(seed, Stored("active-b", length: 20));
            await seed.SaveChangesAsync();
        }

        var fs = new CountingFileSystem(new FileSystem());
        var sql = new SqlCountingInterceptor();
        await using var db = _database.NewContext(null, sql);

        var page = await Unused(db, fs).ListAsync(UnusedFileSort.Size, descending: true, 0, 10, default);

        Assert.Equal(2, page.Files.Count);
        Assert.Equal(2, page.Total);
        Assert.Equal(50, page.TotalBytes);
        Assert.Equal(0, fs.FileInfoCount);
        Assert.Equal(1, sql.UnusedCteQueryCount);
    }

    [PostgresFact]
    public async Task An_unconfirmed_purged_row_whose_file_is_gone_is_confirmed_once_and_skipped_afterward()
    {
        var earlier = DateTime.UtcNow - UnusedFiles.StoppedDeletionAge - TimeSpan.FromMinutes(5);
        int assetId;
        await using (var seed = _database.NewContext())
        {
            var legacy = Asset(seed, Stored("legacy-gone"));
            legacy.PurgedAtUtc = earlier;
            legacy.PurgeConfirmedAtUtc = null;
            File.Delete(legacy.StoragePath);
            await seed.SaveChangesAsync();
            assetId = legacy.Id;
        }

        var fs = new CountingFileSystem(new FileSystem());
        await using var db = _database.NewContext();

        var first = await Unused(db, fs).ListAsync(UnusedFileSort.Size, descending: true, 0, 10, default);
        Assert.Empty(first.Files);
        Assert.True(fs.FileInfoCount > 0);

        var confirmed = await db.AudioAssets.AsNoTracking().SingleAsync(a => a.Id == assetId);
        Assert.NotNull(confirmed.PurgedAtUtc);
        Assert.NotNull(confirmed.PurgeConfirmedAtUtc);

        fs.Reset();
        var second = await Unused(db, fs).ListAsync(UnusedFileSort.Size, descending: true, 0, 10, default);
        Assert.Empty(second.Files);
        Assert.Equal(0, fs.FileInfoCount);
    }

    [PostgresFact]
    public async Task Empty_results_and_skip_past_total_return_exact_totals_in_one_query()
    {
        var sql = new SqlCountingInterceptor();
        await using var db = _database.NewContext(null, sql);

        var empty = await Unused(db).ListAsync(UnusedFileSort.Size, descending: true, 0, 10, default);
        Assert.Empty(empty.Files);
        Assert.Equal(0, empty.Total);
        Assert.Equal(0, empty.TotalBytes);
        Assert.Equal(1, sql.UnusedCteQueryCount);

        Asset(db, Stored("one", length: 30));
        Asset(db, Stored("two", length: 20));
        await db.SaveChangesAsync();

        sql.Reset();
        var exactEnd = await Unused(db).ListAsync(UnusedFileSort.Size, descending: true, skip: 2, take: 10, default);
        Assert.Empty(exactEnd.Files);
        Assert.Equal(2, exactEnd.Total);
        Assert.Equal(50, exactEnd.TotalBytes);
        Assert.Equal(1, sql.UnusedCteQueryCount);

        sql.Reset();
        var pastEnd = await Unused(db).ListAsync(UnusedFileSort.Size, descending: true, skip: 10, take: 10, default);
        Assert.Empty(pastEnd.Files);
        Assert.Equal(2, pastEnd.Total);
        Assert.Equal(50, pastEnd.TotalBytes);
        Assert.Equal(1, sql.UnusedCteQueryCount);
    }

    [PostgresFact]
    public async Task Deleting_confirms_purge_and_reviving_clears_both_purge_timestamps()
    {
        await using var db = _database.NewContext();
        var asset = Asset(db, Stored("revivable"));
        await db.SaveChangesAsync();
        var bytes = await File.ReadAllBytesAsync(asset.StoragePath);

        var deletion = await Unused(db).DeleteAsync([Audio(asset)], default);
        Assert.Equal(1, deletion.Deleted);

        var purged = await db.AudioAssets.AsNoTracking().SingleAsync(a => a.Id == asset.Id);
        Assert.NotNull(purged.PurgedAtUtc);
        Assert.NotNull(purged.PurgeConfirmedAtUtc);

        var staged = Path.Combine(Downloads, "revived.flac");
        await File.WriteAllBytesAsync(staged, bytes);
        var registry = Registry();
        var (stored, revived, _) = await registry.StoreDownloadAsync(db, (await registry.ReadAsync(staged, default))!, default);
        await db.SaveChangesAsync();
        DownloadPublication.Publish(stored);

        Assert.Equal(asset.Id, revived.Id);
        var afterRevive = await db.AudioAssets.AsNoTracking().SingleAsync(a => a.Id == asset.Id);
        Assert.Null(afterRevive.PurgedAtUtc);
        Assert.Null(afterRevive.PurgeConfirmedAtUtc);
    }

    [PostgresFact]
    public async Task DeleteAsync_releases_claim_before_unlinking_files()
    {
        await using var seed = _database.NewContext();
        var asset = Asset(seed, Stored("slow-delete"));
        await seed.SaveChangesAsync();
        var path = asset.StoragePath;

        var enteredDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowDelete = new ManualResetEventSlim(false);
        var fs = new InterceptingDeleteFileSystem(_ =>
        {
            enteredDelete.TrySetResult();
            allowDelete.Wait(TimeSpan.FromSeconds(10));
        });

        await using var db = _database.NewContext();
        var deleteTask = Task.Run(() => Unused(db, fs).DeleteAsync([Audio(asset)], default));
        try
        {
            await enteredDelete.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // TryDelete is actively paused: the path must be delete-reserved, and another writer must
            // acquire AudioAssetRegistry.ClaimAsync without waiting for the delayed delete to return.
            Assert.True(AudioAssetRegistry.IsDeleteReserved(path));
            using (var claimCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            using (await AudioAssetRegistry.ClaimAsync(claimCts.Token))
            {
                Assert.False(deleteTask.IsCompleted);
            }
        }
        finally
        {
            allowDelete.Set();
        }

        var result = await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, result.Deleted);
        Assert.Equal(0, result.InUse);
        Assert.Equal(0, result.Failed);
        Assert.False(File.Exists(path));
        Assert.False(AudioAssetRegistry.IsDeleteReserved(path));
        Assert.NotNull((await seed.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
    }

    [PostgresFact]
    public async Task A_concurrent_download_for_a_reserved_path_waits_for_unlink_and_keeps_its_file()
    {
        await using var seed = _database.NewContext();
        var asset = Asset(seed, Stored("revive-race", length: 24));
        await seed.SaveChangesAsync();
        var path = asset.StoragePath;
        var bytes = await File.ReadAllBytesAsync(path);

        var enteredDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowDelete = new ManualResetEventSlim(false);
        var fs = new InterceptingDeleteFileSystem(_ =>
        {
            enteredDelete.TrySetResult();
            allowDelete.Wait(TimeSpan.FromSeconds(10));
        });

        await using var deleteDb = _database.NewContext();
        var deleteTask = Task.Run(() => Unused(deleteDb, fs).DeleteAsync([Audio(asset)], default));
        Task<(string Stored, int AssetId)> downloadTask;
        try
        {
            await enteredDelete.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(AudioAssetRegistry.IsDeleteReserved(path));

            // Start a concurrent download with the exact same SHA-256 bytes targeting the reserved path.
            var staged = Path.Combine(Downloads, "concurrent-revive.flac");
            await File.WriteAllBytesAsync(staged, bytes);
            downloadTask = Task.Run(async () =>
            {
                await using var downloadDb = _database.NewContext();
                var registry = Registry();
                var facts = (await registry.ReadAsync(staged, default))!;
                var (stored, revived, parked) = await registry.StoreDownloadAsync(downloadDb, facts, default);
                await downloadDb.SaveChangesAsync();
                if (parked)
                    DownloadPublication.Publish(stored);
                return (stored, revived.Id);
            });

            // The download must defer until the deletion reservation clears rather than deleting staged
            // or publishing before TryDelete unlinks the old file.
            await Task.Delay(150);
            Assert.False(downloadTask.IsCompleted);
            Assert.True(File.Exists(staged));
        }
        finally
        {
            allowDelete.Set();
        }

        var deleteResult = await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));
        var (storedPath, revivedId) = await downloadTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new UnusedFileDeletion(1, bytes.Length, 0, 0), deleteResult);
        Assert.Equal(path, storedPath);
        Assert.Equal(asset.Id, revivedId);
        Assert.False(AudioAssetRegistry.IsDeleteReserved(path));
        Assert.True(File.Exists(storedPath));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(storedPath));
        var row = await seed.AudioAssets.AsNoTracking().SingleAsync();
        Assert.Null(row.PurgedAtUtc);
        Assert.Equal(storedPath, row.StoragePath);
    }

    [PostgresFact]
    public async Task Benchmark_50_file_batch_with_20ms_unlink_latency()
    {
        const int batchSize = UnusedFiles.DeleteBatchSize;
        const int unlinkDelayMs = 20;

        await using var seed = _database.NewContext();
        var refs = new List<UnusedFileRef>(batchSize);
        for (var i = 0; i < batchSize; i++)
        {
            var asset = Asset(seed, Stored($"bench-{i:D3}", length: 16));
            refs.Add(new UnusedFileRef(UnusedFileKind.Audio, 0, Path.GetFileName(asset.StoragePath)));
        }
        await seed.SaveChangesAsync();
        var assets = await seed.AudioAssets.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        refs = [.. assets.Select(Audio)];

        var firstDeleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fs = new InterceptingDeleteFileSystem(_ =>
        {
            firstDeleteStarted.TrySetResult();
            Thread.Sleep(unlinkDelayMs);
        });

        await using var db = _database.NewContext();
        var totalSw = Stopwatch.StartNew();
        var deleteTask = Task.Run(() => Unused(db, fs).DeleteAsync(refs, default));

        await firstDeleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Measure concurrent ClaimAsync waiter latency while the 50-file batch is unlinking.
        var waiterLatenciesMs = new List<double>();
        var acquiredWhileDeleting = 0;
        for (var probe = 0; probe < 5; probe++)
        {
            var sw = Stopwatch.StartNew();
            using (await AudioAssetRegistry.ClaimAsync(default))
            {
                sw.Stop();
                waiterLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
                if (!deleteTask.IsCompleted)
                    acquiredWhileDeleting++;
            }
            if (deleteTask.IsCompleted)
                break;
            await Task.Delay(50);
        }

        var result = await deleteTask;
        totalSw.Stop();

        var maxWaitMs = waiterLatenciesMs.Max();
        var avgWaitMs = waiterLatenciesMs.Average();
        output.WriteLine(
            $"50-file x {unlinkDelayMs}ms unlink benchmark: Total={totalSw.Elapsed.TotalMilliseconds:F1}ms, " +
            $"Probes={waiterLatenciesMs.Count}, AcquiredWhileDeleting={acquiredWhileDeleting}, " +
            $"MaxClaimWait={maxWaitMs:F1}ms, AvgClaimWait={avgWaitMs:F1}ms, " +
            $"Samples=[{string.Join(", ", waiterLatenciesMs.Select(m => $"{m:F1}ms"))}]");

        Assert.Equal(batchSize, result.Deleted);
        Assert.Equal(0, result.InUse);
        Assert.Equal(0, result.Failed);
    }

    private sealed class InterceptingDeleteFileSystem(Action<string> onBeforeDelete) : FileSystem
    {
        public override IFileInfoFactory FileInfo => new Factory(this, onBeforeDelete);

        private sealed class Factory(IFileSystem fs, Action<string> onBeforeDelete) : IFileInfoFactory
        {
            public IFileSystem FileSystem => fs;

            public IFileInfo New(string fileName) => new Info(fs, new FileInfo(fileName), onBeforeDelete);

            [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(fileInfo))]
            public IFileInfo? Wrap(FileInfo? fileInfo)
                => fileInfo is null ? null : new Info(fs, fileInfo, onBeforeDelete);
        }

        private sealed class Info(IFileSystem fs, FileInfo instance, Action<string> onBeforeDelete) : FileInfoWrapper(fs, instance)
        {
            public override void Delete()
            {
                onBeforeDelete(FullName);
                base.Delete();
            }
        }
    }

    private WishlistDownloadProcessor Processor() => TestWishlistDownloadProcessor.Create(Options(), []);

    private static async Task<Guid> MemberAsync(MusicHoarderDbContext db)
    {
        var member = new User { Id = Guid.NewGuid(), Email = "member@example.com" };
        db.Users.Add(member);
        await db.SaveChangesAsync();
        return member.Id;
    }

    private sealed class NoMatte : IMusicVideoFileAnalyzer
    {
        public Task<MusicVideoFileMotion?> AnalyzeAsync(string filePath, CancellationToken ct) =>
            Task.FromResult<MusicVideoFileMotion?>(null);

        public Task<MusicVideoMatte?> MeasureMatteAsync(string filePath, CancellationToken ct) =>
            Task.FromResult<MusicVideoMatte?>(null);
    }

    private IndexService Index(MusicHoarderDbContext db, IFileScanner scanner) => new(
        scanner, db, new ScanProgressTracker(), new TestOwnerLookupService(),
        new CoverArtResolver(new FileSystem(), new FixedEmbeddedPictureReader()), Options(), new MusicVideoChannel(),
        NullLogger<IndexService>.Instance);

    /// <summary>Reads a file as the scanner does, then has <paramref name="path"/> deleted before the scan saves.</summary>
    private sealed class DeletesAfterReading(string path, Func<Task> delete) : IFileScanner
    {
        public bool Deleted { get; private set; }

        public async Task<SongMetadata?> ScanFileAsync(string filePath, bool tagsOnly = false, CancellationToken ct = default)
        {
            var read = new SongMetadata
            {
                SourcePath = filePath,
                FileName = Path.GetFileName(filePath),
                Extension = Path.GetExtension(filePath),
                FileSizeBytes = new FileInfo(filePath).Length,
                LastModifiedUtc = File.GetLastWriteTimeUtc(filePath),
                IndexedAtUtc = DateTime.UtcNow,
            };
            if (filePath == path)
            {
                await delete();
                Deleted = true;
            }
            return read;
        }
    }

    private sealed class AfterFirstSave(Func<Task> act) : SaveChangesInterceptor
    {
        private bool _acted;

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (!_acted)
            {
                _acted = true;
                await act();
            }
            return result;
        }
    }

    private static UnusedFileRef Audio(AudioAsset asset) => new(UnusedFileKind.Audio, asset.Id, Path.GetFileName(asset.StoragePath));

    private static UnusedFileRef Clip(SongMusicVideo video) => new(UnusedFileKind.Video, video.Id, Path.GetFileName(video.FilePath!));

    private IOptions<MusicEnricherOptions> Options() => Microsoft.Extensions.Options.Options.Create(
        new MusicEnricherOptions
        {
            SourceDirectory = Source,
            DestinationDirectory = Destination,
            DownloadDirectory = Downloads,
            StorageMode = StorageMode.Hosted,
        });

    private AudioAssetRegistry Registry() => new(Options(), TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance);

    private UnusedFiles Unused(MusicHoarderDbContext db, IFileSystem? fileSystem = null) => new(
        db, Registry(), fileSystem ?? new FileSystem(), Options(), new MutableOptionsMonitor<SyncOptions>(new SyncOptions()),
        TimeProvider.System, NullLogger<UnusedFiles>.Instance);

    private sealed class CountingFileSystem(IFileSystem inner) : IFileSystem
    {
        private readonly CountingFileInfoFactory _fileInfo = new(inner.FileInfo);
        public int FileInfoCount => _fileInfo.Count;
        public void Reset() => _fileInfo.Reset();

        public IFileInfoFactory FileInfo => _fileInfo;
        public IFile File => inner.File;
        public IDirectory Directory => inner.Directory;
        public IDirectoryInfoFactory DirectoryInfo => inner.DirectoryInfo;
        public IDriveInfoFactory DriveInfo => inner.DriveInfo;
        public IFileStreamFactory FileStream => inner.FileStream;
        public IFileSystemWatcherFactory FileSystemWatcher => inner.FileSystemWatcher;
        public IFileVersionInfoFactory FileVersionInfo => inner.FileVersionInfo;
        public IPath Path => inner.Path;
        public IRandomAccess RandomAccess => inner.RandomAccess;

        private sealed class CountingFileInfoFactory(IFileInfoFactory inner) : IFileInfoFactory
        {
            private int _count;
            public int Count => _count;
            public void Reset() => Interlocked.Exchange(ref _count, 0);
            public IFileSystem FileSystem => inner.FileSystem;
            public IFileInfo New(string fileName)
            {
                Interlocked.Increment(ref _count);
                return inner.New(fileName);
            }
            public IFileInfo? Wrap(FileInfo? fileInfo) => inner.Wrap(fileInfo);
        }
    }

    private sealed class SqlCountingInterceptor : DbCommandInterceptor
    {
        private int _unusedCteQueryCount;
        public int UnusedCteQueryCount => _unusedCteQueryCount;
        public void Reset() => Interlocked.Exchange(ref _unusedCteQueryCount, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("unused_audio", StringComparison.Ordinal))
                Interlocked.Increment(ref _unusedCteQueryCount);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private string Stored(string name, int length = 10)
    {
        var bytes = new byte[length];
        System.Text.Encoding.UTF8.GetBytes(name).AsSpan(0, Math.Min(length, name.Length)).CopyTo(bytes);
        var path = Registry().ContentPath(Convert.ToHexStringLower(SHA256.HashData(bytes)), "flac");
        Write(path, bytes);
        return path;
    }

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private string Elsewhere(string name) => Path.Combine(_root, "elsewhere", $"{name}.flac");

    private static AudioAsset Asset(MusicHoarderDbContext db, string path)
    {
        if (!File.Exists(path))
            Write(path, System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(path)));
        var bytes = File.ReadAllBytes(path);
        var asset = new AudioAsset
        {
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            StoragePath = path,
            SizeBytes = bytes.Length,
            Container = "flac",
            CreatedAtUtc = Long,
            LastReferencedAtUtc = Long,
        };
        db.AudioAssets.Add(asset);
        return asset;
    }

    private static SongMetadata Song(MusicHoarderDbContext db, string path, bool deleted = false, Guid? owner = null)
    {
        var song = new SongMetadata
        {
            OwnerUserId = owner ?? Owner,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".flac",
            FileSizeBytes = 1,
            LastModifiedUtc = Long,
            IndexedAtUtc = Long,
            Title = "Title",
            Artist = "Artist",
        };
        if (deleted)
            song.SoftDelete();
        db.Songs.Add(song);
        return song;
    }

    private SongMusicVideo Video(MusicHoarderDbContext db, SongMetadata song, string name, int length)
    {
        var path = Path.Combine(Downloads, "videos", $"{name}.mp4");
        Write(path, new byte[length]);
        var video = new SongMusicVideo { Song = song, FilePath = path, Status = MusicVideoStatus.Ready, FetchedAtUtc = Long };
        db.SongMusicVideos.Add(video);
        return video;
    }

    private static void Item(MusicHoarderDbContext db, string key, WishlistItemStatus status, string path, string? video = null,
        SongMetadata? song = null) =>
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = song?.OwnerUserId ?? Owner,
            DownloadedSong = song,
            SpotifyTrackId = key,
            Title = "Title",
            Artist = "Artist",
            Status = status,
            DownloadedFilePath = path,
            DownloadedVideoFilePath = video,
            UpdatedAtUtc = Long,
        });
}
