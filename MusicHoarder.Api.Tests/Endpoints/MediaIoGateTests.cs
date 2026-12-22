using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Audio;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Endpoints;

public class MediaIoGateTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-media-gate-");

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
    }

    private static DbContextOptions<MusicHoarderDbContext> NewOptions() =>
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

    private static MusicHoarderDbContext NewContext() => new(NewOptions());

    private string TempFile(string name)
    {
        var path = Path.Combine(_tmpDir.FullName, name);
        File.WriteAllBytes(path, [0x01, 0x02, 0x03, 0x04]);
        return path;
    }

    private static SongMetadata NewSong(int id, string sourcePath, string? destinationPath = null) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = sourcePath,
        DestinationPath = destinationPath,
        FileName = Path.GetFileName(sourcePath),
        Extension = Path.GetExtension(sourcePath),
        FileSizeBytes = 4,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Artist",
        Title = "Title",
    };

    private static SongMusicVideo ReadyVideo(int songId, string filePath) => new()
    {
        SongId = songId,
        FilePath = filePath,
        YouTubeVideoId = "vid-gate-1",
        Status = MusicVideoStatus.Ready,
        SyncSource = MusicVideoSyncSource.AutoAligned,
        FetchedAtUtc = DateTime.UtcNow,
    };

    private static SongShare ActiveShare(int id, int songId, string token) => new()
    {
        Id = id,
        Token = token,
        OwnerUserId = WellKnownUsers.OwnerId,
        SongId = songId,
        Scope = ShareScope.Song,
        CreatedAtUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task RunMediaIoAsync_ExceedingConcurrencyLimit_QueuesAsynchronouslyAndCancelsCleanly()
    {
        var limit = SongsEndpoints.MaxMediaIoConcurrency;
        var active = 0;
        var maxObserved = 0;
        var queuedEntered = 0;
        using var allSlotsEntered = new CountdownEvent(limit);
        using var releaseSlots = new ManualResetEventSlim(false);

        var activeTasks = new List<Task<int>>(limit);
        try
        {
            for (var i = 0; i < limit; i++)
            {
                activeTasks.Add(SongsEndpoints.RunMediaIoAsync(() =>
                {
                    var current = Interlocked.Increment(ref active);
                    while (true)
                    {
                        var observed = Volatile.Read(ref maxObserved);
                        if (current <= observed || Interlocked.CompareExchange(ref maxObserved, current, observed) == observed)
                            break;
                    }

                    allSlotsEntered.Signal();
                    releaseSlots.Wait();
                    Interlocked.Decrement(ref active);
                    return current;
                }, CancellationToken.None));
            }

            Assert.True(allSlotsEntered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(limit, Volatile.Read(ref maxObserved));

            // Queue extra tasks beyond MaxMediaIoConcurrency; two will cancel while waiting at the gate,
            // and two will proceed once the active slots release.
            using var cancelCts1 = new CancellationTokenSource();
            using var cancelCts2 = new CancellationTokenSource();
            var canceled1 = SongsEndpoints.RunMediaIoAsync(() => Interlocked.Increment(ref queuedEntered), cancelCts1.Token);
            var canceled2 = SongsEndpoints.RunMediaIoAsync(() => Interlocked.Increment(ref queuedEntered), cancelCts2.Token);
            var waiting1 = SongsEndpoints.RunMediaIoAsync(() => Interlocked.Increment(ref queuedEntered), CancellationToken.None);
            var waiting2 = SongsEndpoints.RunMediaIoAsync(() => Interlocked.Increment(ref queuedEntered), CancellationToken.None);

            Assert.False(canceled1.IsCompleted);
            Assert.False(canceled2.IsCompleted);
            Assert.False(waiting1.IsCompleted);
            Assert.False(waiting2.IsCompleted);
            Assert.Equal(limit, Volatile.Read(ref maxObserved));

            cancelCts1.Cancel();
            cancelCts2.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled1);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled2);
            Assert.Equal(0, Volatile.Read(ref queuedEntered));

            releaseSlots.Set();
            await Task.WhenAll(activeTasks);
            await Task.WhenAll(waiting1, waiting2);

            Assert.Equal(2, Volatile.Read(ref queuedEntered));
            Assert.Equal(limit, Volatile.Read(ref maxObserved));
        }
        finally
        {
            releaseSlots.Set();
            await Task.WhenAll(activeTasks);
        }
    }

    [Fact]
    public async Task RunMediaIoAsync_CancelledImmediatelyAfterStreamOpen_DisposesOpenedStream()
    {
        var path = TempFile("cancel-after-open.mp3");
        using var cts = new CancellationTokenSource();
        FileStream? opened = null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SongsEndpoints.RunMediaIoAsync(
                () =>
                {
                    opened = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        bufferSize: 65536,
                        options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                    cts.Cancel();
                    return opened;
                },
                cts.Token,
                onCanceled: static s => s?.Dispose()));

        Assert.NotNull(opened);
        Assert.True(opened!.SafeFileHandle.IsClosed);
    }

    [Fact]
    public async Task MediaEndpoints_DoNotBlockWhenCoverIoGateIsSaturated()
    {
        var audioPath = TempFile("independent.mp3");
        var videoPath = TempFile("independent.mp4");

        await using var db = NewContext();
        db.Songs.Add(NewSong(1, audioPath));
        db.SongMusicVideos.Add(ReadyVideo(1, videoPath));
        await db.SaveChangesAsync();

        var held = 0;
        try
        {
            for (var i = 0; i < SongsEndpoints.MaxCoverIoConcurrency; i++)
            {
                await SongsEndpoints.CoverIoGate.WaitAsync();
                held++;
            }

            var scope = TestLibraryScope.For(TestUsers.OwnerId);
            var audioResult = await SongsEndpoints.StreamSong(1, null, db, scope, new FakePcmDecoder(), CancellationToken.None);
            var videoResult = await MusicVideoEndpoints.StreamVideo(1, db, scope, CancellationToken.None);
            var infoResult = await MusicVideoEndpoints.GetVideoInfo(1, db, scope, CancellationToken.None);

            var audioStream = Assert.IsType<FileStreamHttpResult>(audioResult);
            var videoStream = Assert.IsType<FileStreamHttpResult>(videoResult);
            var infoOk = Assert.IsType<Ok<MusicVideoEndpoints.VideoInfoDto>>(infoResult);

            Assert.True(audioStream.EnableRangeProcessing);
            Assert.True(videoStream.EnableRangeProcessing);
            Assert.False(infoOk.Value!.FileMissing);

            await audioStream.FileStream.DisposeAsync();
            await videoStream.FileStream.DisposeAsync();
        }
        finally
        {
            if (held > 0)
                SongsEndpoints.CoverIoGate.Release(held);
        }
    }

    [Fact]
    public async Task MediaAndShareEndpoints_CancelledWhileWaitingOnMediaIoGate_ExitBeforeTouchingDisk()
    {
        var audioPath = TempFile("gated-audio.mp3");
        var videoPath = TempFile("gated-video.mp4");

        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(NewSong(1, audioPath));
            seed.SongMusicVideos.Add(ReadyVideo(1, videoPath));
            seed.SongShares.Add(ActiveShare(1, songId: 1, token: "gate-tok"));
            await seed.SaveChangesAsync();
        }

        await using var ownerDb = new MusicHoarderDbContext(options);
        await using var anonDb = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(null));
        var scope = TestLibraryScope.For(TestUsers.OwnerId);
        var wavDecoder = new FakePcmDecoder(frames: 480_000);

        var held = 0;
        try
        {
            for (var i = 0; i < SongsEndpoints.MaxMediaIoConcurrency; i++)
            {
                await SongsEndpoints.MediaIoGate.WaitAsync();
                held++;
            }

            using var cts = new CancellationTokenSource();
            var pendingAudio = SongsEndpoints.StreamSong(1, null, ownerDb, scope, new FakePcmDecoder(), cts.Token);
            var pendingWav = SongsEndpoints.StreamSong(1, "wav", ownerDb, scope, wavDecoder, cts.Token);
            var pendingVideo = MusicVideoEndpoints.StreamVideo(1, ownerDb, scope, cts.Token);
            var pendingInfo = MusicVideoEndpoints.GetVideoInfo(1, ownerDb, scope, cts.Token);
            var pendingSharedAudio = SharesEndpoints.StreamSharedSong("gate-tok", 1, null, anonDb, new FakePcmDecoder(), cts.Token);
            var pendingSharedVideo = SharesEndpoints.StreamSharedSongVideo("gate-tok", 1, anonDb, cts.Token);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingAudio);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingWav);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingVideo);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingInfo);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingSharedAudio);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingSharedVideo);
            Assert.Empty(wavDecoder.Opened);
        }
        finally
        {
            if (held > 0)
                SongsEndpoints.MediaIoGate.Release(held);
        }
    }

    [Fact]
    public async Task SaturatedSlowMediaIo_DoesNotBlockUnrelatedApiRoutes()
    {
        var audioPath = TempFile("slow-nas.mp3");
        var videoPath = TempFile("slow-nas.mp4");

        var options = NewOptions();
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(NewSong(1, audioPath));
            seed.SongMusicVideos.Add(ReadyVideo(1, videoPath));
            seed.SongShares.Add(ActiveShare(1, songId: 1, token: "slow-tok"));
            await seed.SaveChangesAsync();
        }

        var limit = SongsEndpoints.MaxMediaIoConcurrency;
        using var allSlowDiskEntered = new CountdownEvent(limit);
        using var releaseSlowDisk = new ManualResetEventSlim(false);
        var slowDiskTasks = new List<Task<bool>>(limit);
        var burstTasks = new List<Task<IResult>>();

        try
        {
            // Simulate slow NAS I/O saturating every slot of MediaIoGate.
            for (var i = 0; i < limit; i++)
            {
                slowDiskTasks.Add(SongsEndpoints.RunMediaIoAsync(() =>
                {
                    allSlowDiskEntered.Signal();
                    releaseSlowDisk.Wait();
                    return true;
                }, CancellationToken.None));
            }

            Assert.True(allSlowDiskEntered.Wait(TimeSpan.FromSeconds(10)));

            // Queue a burst of audio, video, and anonymous share stream requests behind the saturated gate.
            for (var i = 0; i < 16; i++)
            {
                burstTasks.Add(SongsEndpoints.StreamSongFileAsync(null, audioPath, null, new FakePcmDecoder(), CancellationToken.None));
                burstTasks.Add(MusicVideoEndpoints.StreamVideoFileAsync(ReadyVideo(1, videoPath), CancellationToken.None));
            }

            // While slow disk I/O is still blocked and 32 media requests are queued, unrelated API routes
            // such as GET /api/auth/me must continue responding immediately.
            var meTasks = Enumerable.Range(0, 8)
                .Select(_ => RouteHarness.SendAsync(TestCurrentUserAccessor.OwnerUser, "GET", "/api/auth/me"))
                .ToArray();

            var outcomes = await Task.WhenAll(meTasks);
            Assert.All(outcomes, outcome => Assert.Equal(StatusCodes.Status200OK, outcome.Status));
            Assert.All(burstTasks, task => Assert.False(task.IsCompleted));

            // Unblock slow disk and verify every queued media stream completes cleanly.
            releaseSlowDisk.Set();
            await Task.WhenAll(slowDiskTasks);
            var results = await Task.WhenAll(burstTasks);

            foreach (var result in results)
            {
                var fileStream = Assert.IsType<FileStreamHttpResult>(result);
                Assert.True(fileStream.EnableRangeProcessing);
                await fileStream.FileStream.DisposeAsync();
            }
        }
        finally
        {
            releaseSlowDisk.Set();
            await Task.WhenAll(slowDiskTasks);
            if (burstTasks.Count > 0)
            {
                var completed = await Task.WhenAll(burstTasks);
                foreach (var result in completed)
                {
                    if (result is FileStreamHttpResult fs)
                        await fs.FileStream.DisposeAsync();
                }
            }
        }
    }

    [Fact]
    public async Task StreamSongFileAsync_MissingDestinationInExistingOrMissingDirectory_FallsBackToSource()
    {
        var sourcePath = TempFile("fallback.flac");
        var missingInExistingDir = Path.Combine(_tmpDir.FullName, "missing.flac");
        var missingInMissingDir = Path.Combine(_tmpDir.FullName, "no-such-dir", "missing.flac");

        var r1 = await SongsEndpoints.StreamSongFileAsync(
            missingInExistingDir, sourcePath, null, new FakePcmDecoder(), CancellationToken.None);
        var s1 = Assert.IsType<FileStreamHttpResult>(r1);
        Assert.Equal("audio/flac", s1.ContentType);
        Assert.True(s1.EnableRangeProcessing);
        Assert.Equal(sourcePath, ((FileStream)s1.FileStream).Name);
        await s1.FileStream.DisposeAsync();

        var r2 = await SongsEndpoints.StreamSongFileAsync(
            missingInMissingDir, sourcePath, null, new FakePcmDecoder(), CancellationToken.None);
        var s2 = Assert.IsType<FileStreamHttpResult>(r2);
        Assert.Equal("audio/flac", s2.ContentType);
        Assert.True(s2.EnableRangeProcessing);
        Assert.Equal(sourcePath, ((FileStream)s2.FileStream).Name);
        await s2.FileStream.DisposeAsync();
    }
}
