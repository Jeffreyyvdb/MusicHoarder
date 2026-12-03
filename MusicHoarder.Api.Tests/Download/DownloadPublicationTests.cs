using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// A download is saved as its item's file before the file appears where a scan finds it, so the scan
/// always finds the item too and the song is created linked to it, with the item's intent.
/// </summary>
public sealed class DownloadPublicationTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"mh-publish-{Guid.NewGuid():N}")).FullName;
    private readonly string _database = Guid.NewGuid().ToString("N");

    private string Downloads => Path.Combine(_root, "downloads");

    [Theory]
    [InlineData(StorageMode.Folders)]
    [InlineData(StorageMode.Hosted)]
    public async Task A_download_is_not_where_a_scan_finds_it_until_its_item_is_saved(StorageMode mode)
    {
        var saves = new SaveWatcher();
        await using (var db = NewContext(saves))
        {
            db.WishlistItems.Add(Pending());
            await db.SaveChangesAsync();
            var (_, downloaded) = await Processor(new WritingProvider(), mode).ProcessBatchAsync(db, Owner, default);
            Assert.Equal(1, downloaded);
        }

        var item = await NewContext().WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
        Assert.True(File.Exists(item.DownloadedFilePath));
        Assert.False(saves.FileExistedWhenSaved, "the file was in place before its item said so");
        Assert.Equal(1, saves.DownloadedSaves);
    }

    [Fact]
    public async Task An_interrupted_batch_leaves_nothing_a_scan_would_index()
    {
        using var cts = new CancellationTokenSource();
        await using (var db = NewContext())
        {
            db.WishlistItems.Add(Pending());
            db.WishlistItems.Add(Pending());
            await db.SaveChangesAsync();
            var provider = new WritingProvider(afterWrite: cts.Cancel);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => Processor(provider, StorageMode.Folders).ProcessBatchAsync(db, Owner, cts.Token));
        }

        Assert.Empty(ScannableFiles());

        var leftovers = Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(leftovers);
        await Recover();
        Assert.Equal(leftovers, Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories));

        foreach (var file in leftovers)
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        await Recover();
        Assert.Empty(Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Publishing_a_file_another_process_already_published_succeeds()
    {
        var finalPath = Path.Combine(Downloads, "track.opus");
        var staged = Path.Combine(_root, "staged.opus");
        await File.WriteAllBytesAsync(staged, [1, 2, 3]);
        DownloadPublication.Park(staged, finalPath);
        File.Copy(DownloadPublication.HiddenPathFor(finalPath), finalPath);

        DownloadPublication.Publish(finalPath);

        Assert.Equal([finalPath.Replace('\\', '/')], ScannableFiles());
        Assert.False(File.Exists(DownloadPublication.HiddenPathFor(finalPath)));
    }

    private async Task Recover(StorageMode mode = StorageMode.Folders)
    {
        await using var db = NewContext();
        await Processor(new WritingProvider(), mode).RecoverParkedDownloadsAsync(db, default);
    }

    [Fact]
    public async Task A_file_parked_when_the_process_died_after_the_save_is_published_on_recovery()
    {
        var finalPath = Path.Combine(Downloads, "track.opus").Replace('\\', '/');
        var staged = Path.Combine(_root, "staged.opus");
        await File.WriteAllBytesAsync(staged, [1, 2, 3]);
        DownloadPublication.Park(staged, finalPath);
        await using (var db = NewContext())
        {
            var item = Pending();
            item.Status = WishlistItemStatus.Downloaded;
            item.DownloadedFilePath = finalPath;
            db.WishlistItems.Add(item);
            await db.SaveChangesAsync();
        }

        Assert.Empty(ScannableFiles());

        await Recover();

        Assert.Equal([finalPath], ScannableFiles());
    }

    [Theory]
    [InlineData(StorageMode.Folders)]
    [InlineData(StorageMode.Hosted)]
    public async Task A_batch_whose_save_fails_leaves_nothing_scannable_and_recovery_sweeps_it(StorageMode mode)
    {
        await using (var db = NewContext(new FailingDownloadedSave()))
        {
            db.WishlistItems.Add(Pending());
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<DbUpdateException>(
                () => Processor(new WritingProvider(), mode).ProcessBatchAsync(db, Owner, default));
        }

        Assert.Empty(ScannableFiles());

        var parkedOutsideStaging = Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories)
            .Where(f => !f.Replace('\\', '/').Contains("/.staging/"))
            .ToList();
        Assert.Single(parkedOutsideStaging);

        // Fresh parked files are kept (the save failure could have been ambiguous, or another
        // process may share a Hosted .part file); once older than AbandonedAfter, recovery sweeps them.
        await Recover(mode);
        Assert.Equal(parkedOutsideStaging, Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories)
            .Where(f => !f.Replace('\\', '/').Contains("/.staging/")));

        foreach (var file in parkedOutsideStaging)
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        await Recover(mode);
        var remaining = Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories)
            .Where(f => !f.Replace('\\', '/').Contains("/.staging/"))
            .ToList();
        Assert.Empty(remaining);
    }

    [Fact]
    public async Task A_failed_hosted_batch_does_not_delete_a_parked_file_claimed_by_another_item()
    {
        // Simulate Process A committing itemA (Downloaded) while its hosted .part file is still parked,
        // then Process B downloading the same bytes and hitting a failed SaveChangesAsync.
        var stagedCopy = Path.Combine(_root, "committed-staged.opus");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.opus"), stagedCopy);
        string storedPath;
        await using (var db = NewContext())
        {
            var registry = NewRegistry(StorageMode.Hosted);
            var facts = (await registry.ReadAsync(stagedCopy, default))!;
            var stored = await registry.StoreDownloadAsync(db, facts, default);
            storedPath = stored.Path;
            var itemA = Pending();
            itemA.Status = WishlistItemStatus.Downloaded;
            itemA.DownloadedFilePath = storedPath;
            db.WishlistItems.Add(itemA);
            await db.SaveChangesAsync();
        }
        Assert.True(File.Exists(DownloadPublication.HiddenPathFor(storedPath)));

        await using (var db = NewContext(new FailingDownloadedSave()))
        {
            db.WishlistItems.Add(Pending());
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<DbUpdateException>(
                () => Processor(new WritingProvider(), StorageMode.Hosted).ProcessBatchAsync(db, Owner, default));
        }

        Assert.True(File.Exists(DownloadPublication.HiddenPathFor(storedPath)));

        await Recover(StorageMode.Hosted);
        Assert.Equal([storedPath], ScannableFiles());
    }

    [Fact]
    public async Task A_same_path_redownload_keeping_its_song_link_is_still_published_on_recovery()
    {
        var stagedCopy = Path.Combine(_root, "redownload-staged.opus");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.opus"), stagedCopy);
        string storedPath;
        await using (var db = NewContext())
        {
            var registry = NewRegistry(StorageMode.Hosted);
            var facts = (await registry.ReadAsync(stagedCopy, default))!;
            var stored = await registry.StoreDownloadAsync(db, facts, default);
            storedPath = stored.Path;

            var song = new SongMetadata
            {
                OwnerUserId = Owner,
                SourcePath = storedPath,
                FileName = Path.GetFileName(storedPath),
                Extension = ".opus",
                FileSizeBytes = 1,
                IndexedAtUtc = DateTime.UtcNow,
                LastModifiedUtc = DateTime.UtcNow,
            };
            db.Songs.Add(song);
            await db.SaveChangesAsync();

            var item = Pending();
            item.Status = WishlistItemStatus.Downloaded;
            item.DownloadedFilePath = storedPath;
            item.DownloadedSongId = song.Id;
            db.WishlistItems.Add(item);
            await db.SaveChangesAsync();
        }

        Assert.Empty(ScannableFiles());
        await Recover(StorageMode.Hosted);
        Assert.Equal([storedPath], ScannableFiles());
    }

    [Fact]
    public async Task Recovery_sweeps_abandoned_park_temp_files_without_touching_fresh_ones()
    {
        var rootTemp = Path.Combine(Downloads, $".{Guid.NewGuid():N}.part.tmp");
        var nestedDir = Path.Combine(Downloads, "aa", "bb");
        Directory.CreateDirectory(nestedDir);
        var nestedTemp = Path.Combine(nestedDir, $".{Guid.NewGuid():N}.part.tmp");
        await File.WriteAllBytesAsync(rootTemp, [1, 2, 3]);
        await File.WriteAllBytesAsync(nestedTemp, [4, 5, 6]);

        await Recover(StorageMode.Hosted);
        Assert.True(File.Exists(rootTemp));
        Assert.True(File.Exists(nestedTemp));

        File.SetLastWriteTimeUtc(rootTemp, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(nestedTemp, DateTime.UtcNow.AddDays(-2));
        await Recover(StorageMode.Hosted);
        Assert.False(File.Exists(rootTemp));
        Assert.False(File.Exists(nestedTemp));
    }

    [Fact]
    public async Task Parking_stamps_a_fresh_mtime_so_recovery_does_not_delete_a_file_with_an_old_timestamp()
    {
        var finalPath = Path.Combine(Downloads, "old-upstream.opus").Replace('\\', '/');
        var staged = Path.Combine(_root, "old-staged.opus");
        await File.WriteAllBytesAsync(staged, [1, 2, 3]);
        File.SetLastWriteTimeUtc(staged, DateTime.UtcNow.AddDays(-10));

        DownloadPublication.Park(staged, finalPath);
        var hiddenPath = DownloadPublication.HiddenPathFor(finalPath);
        Assert.True(File.GetLastWriteTimeUtc(hiddenPath) > DateTime.UtcNow.AddMinutes(-1));

        await Recover();
        Assert.True(File.Exists(hiddenPath));
    }

    [Fact]
    public async Task A_hosted_redownload_of_the_same_bytes_keeps_the_song_it_is_linked_to()
    {
        await using (var db = NewContext())
        {
            db.WishlistItems.Add(Pending());
            await db.SaveChangesAsync();
            await Processor(new WritingProvider(), StorageMode.Hosted).ProcessBatchAsync(db, Owner, default);
        }

        int songId;
        await using (var db = NewContext())
        {
            var item = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
            var song = new SongMetadata
            {
                OwnerUserId = Owner,
                SourcePath = item.DownloadedFilePath!,
                FileName = Path.GetFileName(item.DownloadedFilePath!),
                Extension = ".opus",
                FileSizeBytes = 1,
                IndexedAtUtc = DateTime.UtcNow,
                LastModifiedUtc = DateTime.UtcNow,
            };
            db.Songs.Add(song);
            await db.SaveChangesAsync();
            songId = song.Id;
            item.DownloadedSongId = songId;
            item.Status = WishlistItemStatus.Pending;
            await db.SaveChangesAsync();
            await Processor(new WritingProvider(), StorageMode.Hosted).ProcessBatchAsync(db, Owner, default);
        }

        var redownloaded = await NewContext().WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, redownloaded.Status);
        Assert.Equal(songId, redownloaded.DownloadedSongId);
    }

    private IEnumerable<string> ScannableFiles() =>
        Directory.EnumerateFiles(Downloads, "*", SearchOption.AllDirectories)
            .Select(f => f.Replace('\\', '/'))
            .Where(f => !IndexService.HasHiddenSegment(f, IndexService.NormalizeRootPrefix(Downloads)));

    private AudioAssetRegistry NewRegistry(StorageMode mode)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = Path.Combine(_root, "source"),
            DestinationDirectory = Path.Combine(_root, "destination"),
            DownloadDirectory = Downloads,
            DownloadProvider = "fake",
            StorageMode = mode,
        });
        return new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance);
    }

    private WishlistDownloadProcessor Processor(IDownloadProvider provider, StorageMode mode)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = Path.Combine(_root, "source"),
            DestinationDirectory = Path.Combine(_root, "destination"),
            DownloadDirectory = Downloads,
            DownloadProvider = "fake",
            StorageMode = mode,
        });
        return new WishlistDownloadProcessor(
            [provider],
            new DownloadProgressTracker(),
            new FakeMusicVideoDownloader(),
            new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
            TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance);
    }

    private MusicHoarderDbContext NewContext(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(_database);
        if (interceptors.Length > 0)
            options.AddInterceptors(interceptors);
        return new MusicHoarderDbContext(options.Options);
    }

    private static WishlistItem Pending() => new()
    {
        OwnerUserId = Owner,
        SpotifyTrackId = Guid.NewGuid().ToString("N"),
        Origin = WishlistItemOrigin.AlbumCompletion,
        Title = "Title",
        Artist = "Artist",
        Album = "Album",
        DurationMs = 1_000,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private sealed class WritingProvider(Action? afterWrite = null) : IDownloadProvider
    {
        public string Name => "fake";

        public async Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            Directory.CreateDirectory(req.DestinationDirectory);
            var target = Path.Combine(req.DestinationDirectory, $"{Guid.NewGuid():N}.opus");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.opus"), target);
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            await Task.Yield();
            afterWrite?.Invoke();
            ct.ThrowIfCancellationRequested();
            return DownloadResult.Ok(target);
        }
    }

    private sealed class FailingDownloadedSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<WishlistItem>()
                .Any(e => e.Entity.Status == WishlistItemStatus.Downloaded))
                throw new DbUpdateException("the item was deleted meanwhile");
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    /// <summary>Records, at each save that marks an item Downloaded, whether its file already existed.</summary>
    private sealed class SaveWatcher : SaveChangesInterceptor
    {
        public bool FileExistedWhenSaved { get; private set; }
        public int DownloadedSaves { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<WishlistItem>())
            {
                if (entry.State != EntityState.Modified
                    || entry.Entity.Status != WishlistItemStatus.Downloaded
                    || entry.Property(w => w.Status).OriginalValue == WishlistItemStatus.Downloaded)
                    continue;
                DownloadedSaves++;
                FileExistedWhenSaved |= File.Exists(entry.Entity.DownloadedFilePath);
            }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
