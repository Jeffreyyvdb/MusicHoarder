using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Library;
using MusicHoarder.Api.Tests.Download;

namespace MusicHoarder.Api.Tests.Assets;

/// <summary>
/// Verifies that <see cref="AudioAssetRegistry.ClaimAsync"/> is held only for brief metadata
/// transitions — never across HTTP artwork fetches, TagLib writes, SHA-256 hashing, or file
/// deletions — and that restamp path reservations and delete-failure rollbacks preserve safety.
/// </summary>
public sealed class ClaimLockNarrowingTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mh-claim-{Guid.NewGuid():N}");

    private string Source => Path.Combine(_root, "source");
    private string Downloads => Path.Combine(_root, "downloads");
    private string Destination => Path.Combine(_root, "dest");

    public ClaimLockNarrowingTests()
    {
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Downloads);
        Directory.CreateDirectory(Destination);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task ReportAsync_CompletesPromptly_DuringSlowRestampAndHostedBuild()
    {
        const int HostedSongs = 10;
        var dbName = Guid.NewGuid().ToString("N");
        var opts = CreateOptions(StorageMode.Hosted);
        var registry = TestAudioAssets.Registry(opts);
        var fixtureBytes = await File.ReadAllBytesAsync(Path.Combine(FixtureDir, "silence.flac"));

        // Seed a few unique files for HostedLibraryBuilder, 1 song for slow RestampWishlistDownloadsAsync,
        // and 1 managed download song to be removed interactively via SongReportService.ReportAsync.
        var restampPath = Path.Combine(Downloads, "restamp-target.mp3");
        File.Copy(Path.Combine(FixtureDir, "silence.mp3"), restampPath, overwrite: true);

        var reportPath = Path.Combine(Downloads, "wrong-download.flac");
        await File.WriteAllBytesAsync(reportPath, fixtureBytes);

        int reportSongId;
        await using (var seedDb = NewContext(dbName))
        {
            for (var i = 0; i < HostedSongs; i++)
            {
                var path = Path.Combine(Source, $"track-{i:D3}.flac");
                // Append distinct comment bytes so each file has a unique SHA-256 hash.
                var bytes = new byte[fixtureBytes.Length + 4];
                Buffer.BlockCopy(fixtureBytes, 0, bytes, 0, fixtureBytes.Length);
                BitConverter.TryWriteBytes(bytes.AsSpan(fixtureBytes.Length), i);
                await File.WriteAllBytesAsync(path, bytes);
                var song = NewSong(path);
                song.EnrichmentStatus = EnrichmentStatus.Matched;
                seedDb.Songs.Add(song);
            }

            var restampSong = NewSong(restampPath);
            restampSong.Artist = "Old Channel";
            restampSong.Title = "Old Video Title";
            seedDb.Songs.Add(restampSong);

            var reportSong = NewSong(reportPath);
            seedDb.Songs.Add(reportSong);
            await seedDb.SaveChangesAsync();
            reportSongId = reportSong.Id;

            seedDb.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Owner,
                SpotifyTrackId = "sp-restamp-1",
                Artist = "Real Artist",
                Title = "Real Title",
                Album = "Real Album",
                AlbumArt = "https://i.scdn.co/image/slow-cover.jpg",
                DurationMs = 180_000,
                Status = WishlistItemStatus.Downloaded,
                DownloadedSongId = restampSong.Id,
                DownloadedFilePath = Normalize(restampPath),
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await seedDb.SaveChangesAsync();
        }

        var enteredEmbed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEmbedFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowEmbedder = new BlockingArtworkEmbedder(enteredEmbed, allowEmbedFinish);

        var services = new ServiceCollection();
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using var provider = services.BuildServiceProvider();

        var builder = new HostedLibraryBuilder(
            provider.GetRequiredService<IServiceScopeFactory>(),
            registry,
            opts,
            TestPipelineMetrics.Create(),
            NullLogger<HostedLibraryBuilder>.Instance);

        await using var restampDb = NewContext(dbName);
        await using var reportDb = NewContext(dbName);

        var restampTask = EnrichmentEndpoints.RestampWishlistDownloadsAsync(
            restampDb, Owner, slowEmbedder, _ => { }, NullLogger.Instance, CancellationToken.None, registry);
        var buildTask = builder.ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None);

        try
        {
            // Wait until RestampWishlistDownloadsAsync is actively inside its slow artwork HTTP fetch.
            await enteredEmbed.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var realFs = new FileSystem();
            var reportService = new SongReportService(
                reportDb,
                realFs,
                new LibraryDestinationCleaner(realFs),
                opts,
                new MutableOptionsMonitor<SlskdOptions>(new SlskdOptions()),
                registry,
                TestReplacedState.For(reportDb),
                NullLogger<SongReportService>.Instance);

            // Interactive removal must complete promptly without waiting for the blocked artwork fetch.
            // The fetch is held until the finally block, so finishing at all is the proof.
            var result = await reportService.ReportAsync(
                Owner, reportSongId, SongReportReason.WrongSong, null, remove: true, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(SongReportOutcome.Reported, result.Outcome);
            Assert.False(File.Exists(reportPath));
            Assert.False(allowEmbedFinish.Task.IsCompleted);
        }
        finally
        {
            allowEmbedFinish.TrySetResult();
        }

        var (requeued, fileStamped) = await restampTask.WaitAsync(TimeSpan.FromSeconds(30));
        var buildResult = await buildTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, requeued);
        Assert.Equal(1, fileStamped);
        Assert.Equal(HostedSongs, buildResult.Done);
    }

    [Fact]
    public async Task ReportAsync_RollsBackPurgeMarkAndSong_WhenSourceDeleteFails()
    {
        const string staged = "/downloads/locked.opus";
        const string videoPath = "/videos/clip.mp4";
        var inner = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [staged] = new("staged-bytes"),
            [videoPath] = new("video-bytes"),
        });
        var fs = new FailingDeleteFileSystem(inner, staged);

        var dbName = Guid.NewGuid().ToString("N");
        await using var db = NewContext(dbName);
        var asset = new AudioAsset
        {
            Sha256 = new string('a', 64),
            StoragePath = staged,
            SizeBytes = 12,
            Container = "opus",
            CreatedAtUtc = DateTime.UtcNow,
            LastReferencedAtUtc = DateTime.UtcNow,
        };
        db.AudioAssets.Add(asset);
        await db.SaveChangesAsync();

        var song = NewSong(staged);
        song.AudioAssetId = asset.Id;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        db.SongMusicVideos.Add(new SongMusicVideo
        {
            SongId = song.Id,
            FilePath = videoPath,
            YouTubeVideoId = "yt-123",
        });
        var item = new WishlistItem
        {
            OwnerUserId = Owner,
            Title = "Right Song",
            Artist = "Artist",
            Album = "Album",
            DurationMs = 180_000,
            SpotifyTrackId = "sp-1",
            Status = WishlistItemStatus.Downloaded,
            DownloadedSongId = song.Id,
            DownloadedFilePath = staged,
            DownloadedVideoFilePath = videoPath,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();

        var opts = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            DownloadDirectory = "/downloads",
        });
        var registry = TestAudioAssets.Registry(opts);
        var service = new SongReportService(
            db, fs, new LibraryDestinationCleaner(fs), opts,
            new MutableOptionsMonitor<SlskdOptions>(new SlskdOptions()), registry, TestReplacedState.For(db),
            NullLogger<SongReportService>.Instance);

        var result = await service.ReportAsync(Owner, song.Id, SongReportReason.WrongSong, "bad", remove: true, CancellationToken.None);

        Assert.Equal(SongReportOutcome.DeleteFailed, result.Outcome);
        await using var check = NewContext(dbName);
        var reloadedAsset = await check.AudioAssets.SingleAsync();
        Assert.Null(reloadedAsset.PurgedAtUtc);

        var reloadedSong = await check.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Null(reloadedSong.DeletedAtUtc);

        var reloadedItem = await check.WishlistItems.SingleAsync();
        Assert.Equal(WishlistItemStatus.Downloaded, reloadedItem.Status);
        Assert.Equal(song.Id, reloadedItem.DownloadedSongId);
        Assert.Equal(staged, reloadedItem.DownloadedFilePath);
        Assert.Equal(videoPath, reloadedItem.DownloadedVideoFilePath);

        var reloadedVideo = await check.SongMusicVideos.SingleAsync();
        Assert.Equal(videoPath, reloadedVideo.FilePath);
        Assert.Equal("yt-123", reloadedVideo.YouTubeVideoId);

        Assert.Empty(await check.SongReports.ToListAsync());
        Assert.True(inner.File.Exists(videoPath));
    }

    [Fact]
    public async Task AdoptionAndHostedBuilder_SkipDeleteReservedPaths()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var opts = CreateOptions(StorageMode.Hosted);
        var registry = TestAudioAssets.Registry(opts);

        var deleteReservedPath = Path.Combine(Downloads, "reserved-for-delete.flac");
        File.Copy(Path.Combine(FixtureDir, "silence.flac"), deleteReservedPath, overwrite: true);
        File.SetLastWriteTimeUtc(deleteReservedPath, DateTime.UtcNow.AddMinutes(-10));

        int songId;
        await using (var db = NewContext(dbName))
        {
            var song = NewSong(deleteReservedPath);
            song.EnrichmentStatus = EnrichmentStatus.Matched;
            db.Songs.Add(song);
            await db.SaveChangesAsync();
            songId = song.Id;
        }

        var services = new ServiceCollection();
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using var provider = services.BuildServiceProvider();

        using (AudioAssetRegistry.ReserveDeletePaths([deleteReservedPath]))
        {
            Assert.True(AudioAssetRegistry.IsDeleteReserved(deleteReservedPath));

            await using var adoptDb = NewContext(dbName);
            var adoption = new AudioAssetAdoptionService(
                adoptDb, registry, opts, TimeProvider.System, NullLogger<AudioAssetAdoptionService>.Instance);
            var page = await adoption.AdoptNextPageAsync(0, CancellationToken.None);
            Assert.NotNull(page);
            Assert.Equal(0, page.Linked);

            var builder = new HostedLibraryBuilder(
                provider.GetRequiredService<IServiceScopeFactory>(),
                registry, opts, TestPipelineMetrics.Create(), NullLogger<HostedLibraryBuilder>.Instance);
            var build = await builder.ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None);
            Assert.Equal(0, build.Done);

            await using var verifySkipped = NewContext(dbName);
            var song = await verifySkipped.Songs.SingleAsync(s => s.Id == songId);
            Assert.Null(song.AudioAssetId);
            Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        }

        Assert.False(AudioAssetRegistry.IsDeleteReserved(deleteReservedPath));
        await using (var adoptDb = NewContext(dbName))
        {
            var adoption = new AudioAssetAdoptionService(
                adoptDb, registry, opts, TimeProvider.System, NullLogger<AudioAssetAdoptionService>.Instance);
            var page = await adoption.AdoptNextPageAsync(0, CancellationToken.None);
            Assert.NotNull(page);
            Assert.Equal(1, page.Linked);

            var song = await adoptDb.Songs.SingleAsync(s => s.Id == songId);
            Assert.NotNull(song.AudioAssetId);
        }
    }

    [Fact]
    public async Task AdoptionAndHostedBuilder_SkipRestampReservedPaths_AndRestampNeverWritesActiveAssets()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var opts = CreateOptions(StorageMode.Hosted);
        var registry = TestAudioAssets.Registry(opts);

        var reservedPath = Path.Combine(Downloads, "reserved-for-restamp.flac");
        File.Copy(Path.Combine(FixtureDir, "silence.flac"), reservedPath, overwrite: true);
        File.SetLastWriteTimeUtc(reservedPath, DateTime.UtcNow.AddMinutes(-10));

        var activeAssetPath = Path.Combine(Downloads, "already-stored.mp3");
        File.Copy(Path.Combine(FixtureDir, "silence.mp3"), activeAssetPath, overwrite: true);
        var activeOriginalSha = Sha256Of(activeAssetPath);

        int reservedSongId;
        await using (var db = NewContext(dbName))
        {
            var reservedSong = NewSong(reservedPath);
            reservedSong.EnrichmentStatus = EnrichmentStatus.Matched;
            db.Songs.Add(reservedSong);
            await db.SaveChangesAsync();
            reservedSongId = reservedSong.Id;
        }

        // Part A: While reservedPath is reserved for restamp, both Adoption and HostedLibraryBuilder must skip it.
        var services = new ServiceCollection();
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using var provider = services.BuildServiceProvider();

        using (AudioAssetRegistry.ReserveRestampPaths([reservedPath]))
        {
            await using var adoptDb = NewContext(dbName);
            var adoption = new AudioAssetAdoptionService(
                adoptDb, registry, opts, TimeProvider.System, NullLogger<AudioAssetAdoptionService>.Instance);
            var page = await adoption.AdoptNextPageAsync(0, CancellationToken.None);
            Assert.NotNull(page);
            Assert.Equal(0, page.Linked);

            var builder = new HostedLibraryBuilder(
                provider.GetRequiredService<IServiceScopeFactory>(),
                registry, opts, TestPipelineMetrics.Create(), NullLogger<HostedLibraryBuilder>.Instance);
            var build = await builder.ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None);
            Assert.Equal(0, build.Done);

            await using var verifySkipped = NewContext(dbName);
            var song = await verifySkipped.Songs.SingleAsync(s => s.Id == reservedSongId);
            Assert.Null(song.AudioAssetId);
            Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        }

        // Once the restamp reservation is released, adoption links it cleanly.
        await using (var adoptDb = NewContext(dbName))
        {
            var adoption = new AudioAssetAdoptionService(
                adoptDb, registry, opts, TimeProvider.System, NullLogger<AudioAssetAdoptionService>.Instance);
            var page = await adoption.AdoptNextPageAsync(0, CancellationToken.None);
            Assert.NotNull(page);
            Assert.Equal(1, page.Linked);

            var song = await adoptDb.Songs.SingleAsync(s => s.Id == reservedSongId);
            Assert.NotNull(song.AudioAssetId);
        }

        // Part B: RestampWishlistDownloadsAsync must never write tags or embed artwork into an active AudioAsset.
        await using (var db = NewContext(dbName))
        {
            var activeSong = NewSong(activeAssetPath);
            activeSong.Artist = "Wrong Channel";
            activeSong.Title = "Wrong Title";
            db.Songs.Add(activeSong);

            // Active AudioAsset exists at activeAssetPath even before activeSong.AudioAssetId is linked.
            db.AudioAssets.Add(new AudioAsset
            {
                Sha256 = activeOriginalSha,
                StoragePath = Normalize(activeAssetPath),
                SizeBytes = new FileInfo(activeAssetPath).Length,
                Container = "mp3",
                CreatedAtUtc = DateTime.UtcNow,
                LastReferencedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Owner,
                SpotifyTrackId = "sp-active-asset",
                Artist = "Correct Artist",
                Title = "Correct Title",
                Album = "Correct Album",
                AlbumArt = "https://i.scdn.co/image/cover.jpg",
                DurationMs = 180_000,
                Status = WishlistItemStatus.Downloaded,
                DownloadedSongId = activeSong.Id,
                DownloadedFilePath = Normalize(activeAssetPath),
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var embedder = new FakeDownloadArtworkEmbedder();
        await using (var restampDb = NewContext(dbName))
        {
            var (requeued, fileStamped) = await EnrichmentEndpoints.RestampWishlistDownloadsAsync(
                restampDb, Owner, embedder, _ => { }, NullLogger.Instance, CancellationToken.None, registry);
            Assert.Equal(1, requeued);
            Assert.Equal(0, fileStamped);
        }

        Assert.Empty(embedder.Calls);
        Assert.Equal(activeOriginalSha, Sha256Of(activeAssetPath));
    }

    [Fact]
    public async Task FindManyAsync_LoadsTrackedAndPersistedAssets_AndStillHoldsAsyncHashesWithoutTagLib()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var opts = CreateOptions(StorageMode.Hosted);
        var registry = TestAudioAssets.Registry(opts);

        var rawPath = Path.Combine(Source, "not-a-taglib-file.bin");
        await File.WriteAllTextAsync(rawPath, "plain bytes that TagLib cannot parse");
        var rawSha = Sha256Of(rawPath);

        // StillHoldsAsync must succeed via HashAsync without invoking TagLib.File.Create.
        Assert.True(await registry.StillHoldsAsync(rawPath, rawSha, CancellationToken.None));
        await File.WriteAllTextAsync(rawPath, "modified bytes");
        Assert.False(await registry.StillHoldsAsync(rawPath, rawSha, CancellationToken.None));

        var persistedSha = new string('1', 64);
        var localSha = new string('2', 64);
        var missingSha = new string('3', 64);

        await using (var seed = NewContext(dbName))
        {
            seed.AudioAssets.Add(new AudioAsset
            {
                Sha256 = persistedSha,
                StoragePath = "/a.flac",
                SizeBytes = 10,
                Container = "flac",
                CreatedAtUtc = DateTime.UtcNow,
                LastReferencedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = NewContext(dbName);
        var localAsset = new AudioAsset
        {
            Sha256 = localSha,
            StoragePath = "/b.flac",
            SizeBytes = 20,
            Container = "flac",
            CreatedAtUtc = DateTime.UtcNow,
            LastReferencedAtUtc = DateTime.UtcNow,
        };
        db.AudioAssets.Add(localAsset);

        var found = await AudioAssetRegistry.FindManyAsync(db, [persistedSha, localSha, missingSha, persistedSha], CancellationToken.None);
        Assert.Equal(2, found.Count);
        Assert.True(found.ContainsKey(persistedSha));
        Assert.Same(localAsset, found[localSha]);
        Assert.False(found.ContainsKey(missingSha));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private MutableOptionsMonitor<MusicEnricherOptions> CreateOptions(StorageMode mode) =>
        new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
        {
            SourceDirectory = Source,
            DownloadDirectory = Downloads,
            DestinationDirectory = Destination,
            StorageMode = mode,
            ScanSettleSeconds = 60,
            LibraryBuilderBatchSize = 100,
            AudioAssetAdoptionBatchSize = 200,
        });

    private static SongMetadata NewSong(string path)
    {
        var info = File.Exists(path) ? new FileInfo(path) : null;
        return new SongMetadata
        {
            OwnerUserId = Owner,
            SourcePath = Normalize(path),
            FileName = Path.GetFileName(path),
            Extension = Path.GetExtension(path).ToLowerInvariant(),
            FileSizeBytes = info?.Length ?? 12,
            LastModifiedUtc = info?.LastWriteTimeUtc ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = "Title",
            Album = "Album",
            DurationMs = 180_000,
        };
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static string Sha256Of(string path)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class BlockingArtworkEmbedder(TaskCompletionSource entered, TaskCompletionSource allowFinish) : IDownloadArtworkEmbedder
    {
        public async Task<bool> EmbedAsync(string filePath, string? imageUrl, CancellationToken ct = default)
        {
            entered.TrySetResult();
            await allowFinish.Task.WaitAsync(ct);
            return false;
        }
    }

    private sealed class FailingDeleteFileSystem(MockFileSystem inner, string failPath)
        : DelegatingFileSystem(inner, new FailingFile(inner, failPath))
    {
        private sealed class FailingFile(MockFileSystem inner, string failPath) : MockFile(inner)
        {
            public override void Delete(string path)
            {
                if (string.Equals(path.Replace('\\', '/'), failPath, StringComparison.Ordinal))
                    throw new IOException("Simulated delete failure");
                base.Delete(path);
            }
        }
    }
}
