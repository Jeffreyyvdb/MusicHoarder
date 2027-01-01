using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// A finished download is recorded, put in place and made a song while the rest of its batch is still
/// being fetched, and the end of a run is the same however its batches were cut into groups.
/// </summary>
public sealed class PublishWhileFetchingTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly Guid Member = TestUsers.FriendId;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"mh-while-{Guid.NewGuid():N}")).FullName;

    private string Downloads => Path.Combine(_root, "downloads");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [PostgresTheory]
    [InlineData(StorageMode.Folders)]
    [InlineData(StorageMode.Hosted)]
    public async Task The_owners_first_song_is_there_while_the_second_is_still_being_fetched(StorageMode mode)
    {
        await using var database = await SeedAsync((Owner, "one"), (Owner, "two"));
        var source = new GatedProvider("two");
        var (worker, jobs, index) = Worker(database, mode, source);

        await worker.StartAsync(default);
        try
        {
            Assert.True(jobs.TryStartJob(JobType.Download, out _, out _));
            await UntilAsync(async () => await TitlesAsync(database, Owner) is ["one"]);
            Assert.Equal("Running", jobs.GetStepSnapshot(JobType.Download).Status);
            Assert.Equal(0, index.FullScans);

            source.Open("two");
            await UntilAsync(() => Task.FromResult(jobs.GetStepSnapshot(JobType.Download).Status == "Completed" && index.FullScans == 1));
            Assert.Equal(["one", "two"], await TitlesAsync(database, Owner));
        }
        finally
        {
            await worker.StopAsync(default);
        }
        await AssertWholeAsync(database, files: 2);
    }

    [PostgresFact]
    public async Task A_members_first_song_is_there_while_the_second_is_still_being_fetched()
    {
        await using var database = await SeedAsync((Member, "one"), (Member, "two"));
        var source = new GatedProvider("two");
        await using var db = database.NewContext();
        var batch = Processor(StorageMode.Hosted, source).ProcessBatchAsync(db, Member, default);

        await UntilAsync(async () => await TitlesAsync(database, Member) is ["one"]);
        Assert.False(batch.IsCompleted);

        source.Open("two");
        Assert.Equal((2, 2), await batch);
        Assert.Equal(["one", "two"], await TitlesAsync(database, Member));
        Assert.Empty(await TitlesAsync(database, Owner));
        await AssertWholeAsync(database, files: 2);
    }

    [PostgresFact]
    public async Task A_cancelled_run_keeps_what_was_finished_and_gives_back_the_rest()
    {
        await using var database = await SeedAsync((Owner, "one"), (Owner, "two"), (Owner, "three"));
        var source = new GatedProvider("two", "three");
        var (worker, jobs, _) = Worker(database, StorageMode.Hosted, source);

        await worker.StartAsync(default);
        try
        {
            Assert.True(jobs.TryStartJob(JobType.Download, out _, out _));
            await UntilAsync(async () => await TitlesAsync(database, Owner) is ["one"]);
            Assert.True(jobs.Cancel());
            await UntilAsync(async () => await CountAsync(database, WishlistItemStatus.Pending) == 2);
            Assert.Equal("Cancelled", jobs.GetStepSnapshot(JobType.Download).Status);
            Assert.Equal(["one"], await TitlesAsync(database, Owner));

            source.Open("two");
            source.Open("three");
            Assert.True(jobs.TryStartJob(JobType.Download, out _, out _));
            await UntilAsync(async () => (await TitlesAsync(database, Owner)).Count == 3);
        }
        finally
        {
            await worker.StopAsync(default);
        }
        await AssertWholeAsync(database, files: 3);
    }

    /// <summary>
    /// The process dies at its n-th save, before the save reached the database or after it did, and a new
    /// one starts.
    /// </summary>
    [PostgresTheory]
    [InlineData(StorageMode.Hosted, false)]
    [InlineData(StorageMode.Hosted, true)]
    [InlineData(StorageMode.Folders, false)]
    [InlineData(StorageMode.Folders, true)]
    public async Task Dying_at_any_save_loses_and_doubles_nothing(StorageMode mode, bool saved)
    {
        Guid[] accounts = mode == StorageMode.Hosted ? [Owner, Member] : [Owner];
        var died = 0;
        for (var save = 1; ; save++)
        {
            Directory.CreateDirectory(Downloads);
            await using var database = await SeedAsync(
                [.. accounts.SelectMany(a => new[] { (a, "one"), (a, "two"), (a, "three") })]);
            var crash = new DiesAtSave(save, saved);
            foreach (var account in accounts)
            {
                // Each download waits for the group before it, so a busy machine cannot save all three as one.
                var groups = 0;
                var source = new GatedProvider { WaitFor = n => Volatile.Read(ref groups) >= n };
                try
                {
                    await using var db = database.NewContext(null, crash);
                    await Processor(mode, source, TimeSpan.Zero, concurrency: 1)
                        .ProcessBatchAsync(db, account, default, onPublished: async published =>
                        {
                            await ShowAsync(database, mode, published, crash);
                            Interlocked.Increment(ref groups);
                        });
                }
                catch (Exception) when (crash.Died) { break; }
            }

            await using (var db = database.NewContext())
            {
                var processor = Processor(mode, new GatedProvider());
                await processor.RecoverParkedDownloadsAsync(db, default);
                foreach (var account in accounts)
                {
                    await processor.LinkDownloadedItemsAsync(db, account, default);
                    await processor.ResetStaleDownloadingAsync(db, account, default);
                }
            }
            foreach (var account in accounts)
            {
                await using var db = database.NewContext();
                await Processor(mode, new GatedProvider()).ProcessBatchAsync(db, account, default);
            }
            await using (var db = database.NewContext())
            {
                await OwnerAwareDownloadTests.Index(db, Options(mode)).IndexAsync(Guid.NewGuid(), Downloads);
                await Processor(mode, new GatedProvider()).LinkDownloadedItemsAsync(db, Owner, default);
            }

            foreach (var account in accounts)
                Assert.Equal(["one", "three", "two"], await TitlesAsync(database, account));
            // In hosted storage both accounts' songs are the same bytes, so they share the files.
            await AssertWholeAsync(database, files: 3);
            Directory.Delete(Downloads, recursive: true);
            if (!crash.Died) break;
            died++;
        }
        // The claim, then at least a record and a song save for each of the three groups.
        Assert.True(died >= 7, $"only {died} saves were tried");
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requests_for_the_same_bytes_in_two_groups_share_one_song(bool owner)
    {
        var account = owner ? Owner : Member;
        await using var database = await SeedAsync((account, "same"), (account, "same"));
        await using (var db = database.NewContext())
        {
            // The first makes an album fill; the second, asked for, must lift it to one they chose.
            var first = await db.WishlistItems.IgnoreQueryFilters().OrderBy(w => w.Id).FirstAsync();
            first.Origin = WishlistItemOrigin.AlbumCompletion;
            await db.SaveChangesAsync();
        }

        var groups = await RunInGroupsAsync(database, account);

        Assert.Equal(2, groups);
        await using var check = database.NewContext();
        var song = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(SongAcquisitionIntent.Explicit, song.AcquisitionIntent);
        await AssertWholeAsync(database, files: 1);
    }

    [PostgresFact]
    public async Task A_song_removed_between_two_groups_comes_back_with_the_second_request_for_its_file()
    {
        await using var database = await SeedAsync((Member, "same"), (Member, "same"));

        await RunInGroupsAsync(database, Member, async () =>
        {
            await using var db = database.NewContext();
            if (await db.Songs.IgnoreQueryFilters().SingleAsync() is { DeletedAtUtc: null } song
                && await db.WishlistItems.IgnoreQueryFilters().CountAsync(w => w.DownloadedSongId != null) == 1)
            {
                song.SoftDelete();
                await db.SaveChangesAsync();
            }
        });

        Assert.Equal(["same"], await TitlesAsync(database, Member));
        await AssertWholeAsync(database, files: 1);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_cannot_be_put_in_place_fails_its_own_request_only(bool owner)
    {
        var account = owner ? Owner : Member;
        await using var database = await SeedAsync((account, "one"), (account, "two"), (account, "three"));

        await RunInGroupsAsync(database, account, loseParkedFileOf: 2);

        Assert.Equal(2, (await TitlesAsync(database, account)).Count);
        Assert.Equal(1, await CountAsync(database, WishlistItemStatus.Failed));
        await using (var db = database.NewContext())
        {
            var failed = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Status == WishlistItemStatus.Failed);
            Assert.Null(failed.DownloadedSongId);
            Assert.NotNull(failed.NextAttemptAtUtc);
            failed.Status = WishlistItemStatus.Pending;
            await db.SaveChangesAsync();
        }

        await RunInGroupsAsync(database, account);
        Assert.Equal(["one", "three", "two"], await TitlesAsync(database, account));
        await AssertWholeAsync(database, files: 3);
    }

    [PostgresFact]
    public async Task One_group_and_many_groups_end_the_same()
    {
        var ends = new List<string>();
        foreach (var interval in new[] { TimeSpan.Zero, TimeSpan.FromHours(1) })
        {
            Directory.CreateDirectory(Downloads);
            await using var database = await SeedAsync(
                [.. new[] { "a", "b", "b", "c", "d" }.SelectMany(t => new[] { (Owner, t), (Member, t) })]);
            foreach (var account in new[] { Owner, Member })
            {
                await using var db = database.NewContext();
                await Processor(StorageMode.Hosted, new GatedProvider(), interval)
                    .ProcessBatchAsync(db, account, default, onPublished: p => ShowAsync(database, StorageMode.Hosted, p));
            }
            await using (var db = database.NewContext())
            {
                Assert.Equal(0, (await OwnerAwareDownloadTests.Index(db, Options(StorageMode.Hosted)).IndexAsync(Guid.NewGuid(), Downloads)).NewFiles);
                var items = await db.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong)
                    .OrderBy(w => w.Id).ToListAsync();
                ends.Add(string.Join('\n', items.Select(w =>
                    $"{w.OwnerUserId} {w.Title} {w.Status} {w.AttemptCount} {w.DownloadedFilePath} {w.LastError} "
                    + $"{w.DownloadedSong!.OwnerUserId} {w.DownloadedSong.SourcePath} {w.DownloadedSong.AcquisitionIntent} {w.DownloadedSong.DeletedAtUtc}")));
            }
            await AssertWholeAsync(database, files: 4);
            Directory.Delete(Downloads, recursive: true);
        }
        Assert.Equal(ends[1], ends[0]);
    }

    [PostgresFact]
    public async Task Indexing_new_files_leaves_every_other_song_alone()
    {
        await using var database = await SeedAsync((Owner, "one"));
        await using (var db = database.NewContext())
        {
            db.Songs.Add(new SongMetadata
            {
                OwnerUserId = Owner, SourcePath = $"{Downloads}/gone.opus", FileName = "gone.opus", Extension = ".opus",
                FileSizeBytes = 1, LastModifiedUtc = DateTime.UtcNow, IndexedAtUtc = DateTime.UtcNow, Title = "gone",
            });
            await db.SaveChangesAsync();
        }

        await RunInGroupsAsync(database, Owner);

        Assert.Equal(["gone", "one"], await TitlesAsync(database, Owner));
    }

    [PostgresFact]
    public async Task A_scan_that_listed_a_file_before_it_became_a_song_does_not_reset_that_song()
    {
        await using var database = await SeedAsync((Owner, "one"));
        await using (var db = database.NewContext())
            await Processor(StorageMode.Hosted, new GatedProvider()).ProcessBatchAsync(db, Owner, default);

        await using var scanDb = database.NewContext();
        await OwnerAwareDownloadTests.Index(scanDb, Options(StorageMode.Hosted), whileScanning: async () =>
        {
            await using var db = database.NewContext();
            var path = (await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).DownloadedFilePath!;
            await OwnerAwareDownloadTests.Index(db, Options(StorageMode.Hosted)).IndexNewFilesAsync([path], default);
            var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
            song.EnrichmentStatus = EnrichmentStatus.Matched;
            await db.SaveChangesAsync();
        }).IndexAsync(Guid.NewGuid(), Downloads);

        await using var check = database.NewContext();
        Assert.Equal(EnrichmentStatus.Matched, (await check.Songs.IgnoreQueryFilters().SingleAsync()).EnrichmentStatus);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    /// <summary>One batch, one download at a time, each recorded on its own. Returns how many groups there were.</summary>
    private async Task<int> RunInGroupsAsync(
        PostgresTestDatabase database, Guid account, Func<Task>? afterEach = null, int loseParkedFileOf = 0)
    {
        var groups = 0;
        // A group that published nothing is not heard of.
        var source = new GatedProvider { WaitFor = n => Volatile.Read(ref groups) >= n - (loseParkedFileOf > 0 && n >= loseParkedFileOf ? 1 : 0) };
        await using var db = loseParkedFileOf > 0
            ? database.NewContext(null, new LosesParkedFile(loseParkedFileOf))
            : database.NewContext();
        await Processor(StorageMode.Hosted, source, TimeSpan.Zero, concurrency: 1).ProcessBatchAsync(
            db, account, default, onPublished: async published =>
            {
                await ShowAsync(database, StorageMode.Hosted, published);
                if (afterEach is not null) await afterEach();
                Interlocked.Increment(ref groups);
            });
        return groups;
    }

    /// <summary>What the worker does with a group: the owner's files become songs.</summary>
    private async Task ShowAsync(
        PostgresTestDatabase database, StorageMode mode, PublishedDownloads published, IInterceptor? interceptor = null)
    {
        if (!published.ForLibraryOwner) return;
        await using var db = interceptor is null ? database.NewContext() : database.NewContext(null, interceptor);
        await OwnerAwareDownloadTests.Index(db, Options(mode)).IndexNewFilesAsync(published.Paths, default);
        await Processor(mode, new GatedProvider()).LinkDownloadedItemsAsync(db, Owner, default);
    }

    private static async Task<PostgresTestDatabase> SeedAsync(params (Guid Owner, string Title)[] requests)
    {
        var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        db.Users.Add(DownloadOwnersTests.Account(Member, UserRole.Member, Capability.DownloadMusic));
        foreach (var (owner, title) in requests)
        {
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = owner, Title = title, Artist = "Artist", Album = "Album", DurationMs = 1_000,
                YouTubeVideoId = Guid.NewGuid().ToString("N")[..11], SourceUrl = $"https://example.test/{title}",
                Status = WishlistItemStatus.Pending, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        return database;
    }

    /// <summary>Every request has its live song, every song and asset its whole file, and no file is left over.</summary>
    private async Task AssertWholeAsync(PostgresTestDatabase database, int files)
    {
        await using var db = database.NewContext();
        var fixture = new FileInfo(Fixture).Length;
        foreach (var item in await db.WishlistItems.IgnoreQueryFilters().Include(w => w.DownloadedSong).ToListAsync())
        {
            Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
            Assert.NotNull(item.DownloadedSong);
            Assert.Null(item.DownloadedSong.DeletedAtUtc);
            Assert.Equal(item.OwnerUserId, item.DownloadedSong.OwnerUserId);
            Assert.Equal(item.DownloadedFilePath, item.DownloadedSong.SourcePath);
            Assert.InRange(new FileInfo(item.DownloadedFilePath!).Length, fixture, long.MaxValue);
        }
        var songs = await db.Songs.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(songs.Count, songs.Select(s => (s.OwnerUserId, s.SourcePath)).Distinct().Count());
        var published = Directory.EnumerateFiles(Downloads, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Where(f => !IndexService.HasHiddenSegment(f, IndexService.NormalizeRootPrefix(Downloads)))
            .Order().ToList();
        Assert.Equal(files, published.Count);
        Assert.Equal(published, songs.Select(s => s.SourcePath).Distinct().Order());
    }

    private static async Task<List<string?>> TitlesAsync(PostgresTestDatabase database, Guid owner)
    {
        await using var db = database.NewContext();
        return await db.Songs.IgnoreQueryFilters().Where(s => s.OwnerUserId == owner && s.DeletedAtUtc == null)
            .Select(s => s.Title).OrderBy(t => t).ToListAsync();
    }

    private static async Task<int> CountAsync(PostgresTestDatabase database, WishlistItemStatus status)
    {
        await using var db = database.NewContext();
        return await db.WishlistItems.IgnoreQueryFilters().CountAsync(w => w.Status == status);
    }

    private static async Task UntilAsync(Func<Task<bool>> reached)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await reached())
        {
            Assert.True(DateTime.UtcNow < deadline, "it did not happen in time");
            await Task.Delay(20);
        }
    }

    private MutableOptionsMonitor<MusicEnricherOptions> Options(StorageMode mode, int concurrency = 2) =>
        new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
        {
            SourceDirectory = Path.Combine(_root, "source"),
            DestinationDirectory = Path.Combine(_root, "destination"),
            DownloadDirectory = Downloads,
            DownloadProvider = "gated",
            EnableWishlistDownloads = true,
            DownloadIdleDelaySeconds = 1,
            DownloadConcurrency = concurrency,
            StorageMode = mode,
        });

    private WishlistDownloadProcessor Processor(
        StorageMode mode, IDownloadProvider provider, TimeSpan? interval = null, int concurrency = 2)
    {
        var options = Options(mode, concurrency);
        return new WishlistDownloadProcessor(
            [provider], new DownloadProgressTracker(), new FakeMusicVideoDownloader(), new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
            TestDownloadedSongRows.Create(), options, NullLogger<WishlistDownloadProcessor>.Instance,
            TestProviderChains.Downloads(options.CurrentValue, [provider]))
        {
            CommitInterval = interval ?? TimeSpan.FromSeconds(30),
        };
    }

    private (DownloadBackgroundService Worker, JobManager Jobs, ScanCounter Scans) Worker(
        PostgresTestDatabase database, StorageMode mode, IDownloadProvider provider)
    {
        var scans = new ScanCounter();
        var services = new ServiceCollection()
            .AddScoped(_ => database.NewContext())
            .AddScoped(_ => Processor(mode, provider))
            .AddScoped<IIndexService>(sp => new CountingIndex(
                OwnerAwareDownloadTests.Index(sp.GetRequiredService<MusicHoarderDbContext>(), Options(mode)), scans))
            .BuildServiceProvider();
        var jobs = new JobManager();
        return (new DownloadBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(), jobs, new DownloadProgressTracker(),
            new TestOwnerLookupService(), Options(mode), new FakeRuntimeSettings(),
            NullLogger<DownloadBackgroundService>.Instance), jobs, scans);
    }

    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.opus");

    /// <summary>
    /// Writes a file per request, its bytes decided by the title. A closed title waits until it is opened,
    /// and <see cref="WaitFor"/> can hold the n-th request (from 0) back.
    /// </summary>
    private sealed class GatedProvider(params string[] closed) : IDownloadProvider
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new(
            closed.ToDictionary(t => t, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        private int _asked = -1;

        public string Name => "gated";
        public Func<int, bool>? WaitFor { get; init; }
        public void Open(string title) => _gates[title].TrySetResult();

        public async Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            var number = Interlocked.Increment(ref _asked);
            while (WaitFor is not null && !WaitFor(number))
                await Task.Delay(5, ct);
            if (_gates.TryGetValue(req.Title, out var gate))
                await gate.Task.WaitAsync(ct);
            Directory.CreateDirectory(req.DestinationDirectory);
            var target = Path.Combine(req.DestinationDirectory, $"{Guid.NewGuid():N}.opus");
            File.Copy(Fixture, target);
            return DownloadResult.Ok(target);
        }
    }

    private sealed class ScanCounter
    {
        public int FullScans;
    }

    private sealed class CountingIndex(IIndexService inner, ScanCounter scans) : IIndexService
    {
        public async Task<IndexResult> IndexAsync(
            Guid scanId, string directoryPath, bool reportProgress = true, CancellationToken cancellationToken = default)
        {
            var result = await inner.IndexAsync(scanId, directoryPath, reportProgress, cancellationToken);
            Interlocked.Increment(ref scans.FullScans);
            return result;
        }

        public Task<int> IndexNewFilesAsync(IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken) =>
            inner.IndexNewFilesAsync(filePaths, cancellationToken);
    }

    /// <summary>Fails every save from the n-th on, as a process that is gone would.</summary>
    private sealed class DiesAtSave(int save, bool saved) : SaveChangesInterceptor
    {
        private int _saves;
        public bool Died { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!Died) _saves++;
            if (Died || (!saved && _saves == save)) Die();
            return base.SavingChangesAsync(eventData, result, ct);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            if (saved && _saves == save) Die();
            return base.SavedChangesAsync(eventData, result, ct);
        }

        private void Die()
        {
            Died = true;
            throw new InvalidOperationException("the process died");
        }
    }

    /// <summary>Deletes the file the n-th recorded download waits in, right after its save.</summary>
    private sealed class LosesParkedFile(int number) : SaveChangesInterceptor
    {
        private readonly HashSet<string> _seen = [];

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            foreach (var path in eventData.Context!.ChangeTracker.Entries<WishlistItem>().Select(e => e.Entity.DownloadedFilePath).OfType<string>())
                if (File.Exists(DownloadPublication.HiddenPathFor(path)) && _seen.Add(path) && _seen.Count == number)
                    File.Delete(DownloadPublication.HiddenPathFor(path));
            return base.SavedChangesAsync(eventData, result, ct);
        }
    }
}
