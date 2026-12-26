using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Audio;

public sealed class TranscodeCacheServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mh-transcode-");
    private readonly string _cacheDir;
    private readonly List<TranscodeCacheService> _services = [];

    public TranscodeCacheServiceTests()
    {
        _cacheDir = Path.Combine(_root.FullName, "cache");
    }

    public void Dispose()
    {
        foreach (var service in _services)
            service.Dispose();
        try { _root.Delete(recursive: true); }
        catch (IOException) { }
    }

    private string WriteStubFfmpeg(string scriptBody)
    {
        var path = Path.Combine(_root.FullName, $"ffmpeg-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + scriptBody + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private TranscodeCacheService CreateService(
        string ffmpegPath,
        int concurrency = 4,
        int shareConcurrency = 2,
        long maxBytes = 1024 * 1024 * 10,
        TimeSpan? maxWait = null,
        TimeSpan? lruTouchCooldown = null,
        Func<CancellationToken, Task>? onBeforeEvictionScanAsync = null)
    {
        var service = new TranscodeCacheService(
            _cacheDir,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                FfmpegPath = ffmpegPath,
                StreamDecodeConcurrency = concurrency,
                ShareStreamDecodeConcurrency = shareConcurrency,
                TranscodeCacheMaxBytes = maxBytes,
            }),
            NullLogger<TranscodeCacheService>.Instance)
        {
            MaxWait = maxWait ?? WavStreamResult.ReplyWithin,
            LruTouchCooldown = lruTouchCooldown ?? TimeSpan.FromMinutes(1),
            OnBeforeEvictionScanAsync = onBeforeEvictionScanAsync,
        };
        _services.Add(service);
        return service;
    }

    private static DefaultHttpContext CreateHttpContext(string? range = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var http = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
        };
        http.Request.Method = HttpMethods.Get;
        http.Response.Body = new MemoryStream();
        if (range is not null)
            http.Request.Headers.Range = range;
        return http;
    }

    [Theory]
    [InlineData(null, StreamFormat.Original)]
    [InlineData("", StreamFormat.Original)]
    [InlineData("wav", StreamFormat.Wav)]
    [InlineData("WAV", StreamFormat.Wav)]
    [InlineData("aac", StreamFormat.Aac)]
    [InlineData("AAC", StreamFormat.Aac)]
    [InlineData("opus", StreamFormat.Opus)]
    [InlineData("mp3", StreamFormat.Mp3)]
    public void StreamFormats_TryParse_accepts_known_formats(string? raw, StreamFormat expected)
    {
        Assert.True(StreamFormats.TryParse(raw, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null, 192)]
    [InlineData(128, 128)]
    [InlineData(192, 192)]
    [InlineData(256, 256)]
    [InlineData(320, 320)]
    public void StreamFormats_TryParseBitrate_accepts_allowed_values(int? raw, int expected)
    {
        Assert.True(StreamFormats.TryParseBitrate(raw, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(96)]
    [InlineData(512)]
    [InlineData(-1)]
    public void StreamFormats_TryParseBitrate_rejects_disallowed_values(int raw)
    {
        Assert.False(StreamFormats.TryParseBitrate(raw, out _));
    }

    [Fact]
    public void Arguments_build_faststart_mp4_for_aac_and_ogg_for_opus()
    {
        var aacArgs = TranscodeCacheService.Arguments("/music/track.flac", StreamFormat.Aac, 192, "/tmp/out.m4a");
        Assert.Contains("aac", aacArgs);
        Assert.Contains("192k", aacArgs);
        Assert.Contains("+faststart", aacArgs);
        Assert.Contains("mp4", aacArgs);

        var opusArgs = TranscodeCacheService.Arguments("/music/track.flac", StreamFormat.Opus, 128, "/tmp/out.opus");
        Assert.Contains("libopus", opusArgs);
        Assert.Contains("128k", opusArgs);
        Assert.Contains("ogg", opusArgs);
        // The ETag names the source, so the same source must always give the same bytes.
        Assert.Contains("+bitexact", opusArgs);

        var mp3Args = TranscodeCacheService.Arguments("/music/track.flac", StreamFormat.Mp3, 256, "/tmp/out.mp3");
        Assert.Contains("libmp3lame", mp3Args);
        Assert.Contains("256k", mp3Args);
        Assert.Contains("mp3", mp3Args);
    }

    [LinuxFact]
    public async Task Transcode_caches_result_and_repeat_request_spawns_zero_ffmpeg_processes()
    {
        var source = Path.Combine(_root.FullName, "track.flac");
        await File.WriteAllBytesAsync(source, new byte[1024]);

        var countFile = Path.Combine(_root.FullName, "invocations.txt");
        // Last argument is the output file path.
        var ffmpeg = WriteStubFfmpeg(
            $"echo x >> '{countFile}'\n" +
            "for last; do true; done\n" +
            "printf 'FAKE-AAC-STREAM-DATA-0123456789' > \"$last\"");

        var service = CreateService(ffmpeg);

        var first = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 192);
        Assert.Equal(TranscodeOutcome.Ok, first.Outcome);
        Assert.False(first.FromCache);
        Assert.Equal("audio/mp4", first.ContentType);
        Assert.True(File.Exists(first.FilePath));

        var second = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 192);
        Assert.Equal(TranscodeOutcome.Ok, second.Outcome);
        Assert.True(second.FromCache);
        Assert.Equal(first.FilePath, second.FilePath);

        var lines = await File.ReadAllLinesAsync(countFile);
        Assert.Single(lines);
    }

    [LinuxFact]
    public async Task StreamSongFileAsync_serves_200_and_206_range_headers_for_aac_transcode()
    {
        var source = Path.Combine(_root.FullName, "album-track.flac");
        await File.WriteAllBytesAsync(source, new byte[2048]);

        var ffmpeg = WriteStubFfmpeg(
            "for last; do true; done\n" +
            "printf '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ' > \"$last\"");
        var service = CreateService(ffmpeg);

        var result200 = await SongsEndpoints.StreamSongFileAsync(
            null, source, "aac", new FakePcmDecoder(), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var http200 = CreateHttpContext();
        await result200.ExecuteAsync(http200);

        Assert.Equal(StatusCodes.Status200OK, http200.Response.StatusCode);
        Assert.Equal("audio/mp4", http200.Response.ContentType);
        Assert.Equal("bytes", http200.Response.Headers.AcceptRanges);
        Assert.Equal(36, http200.Response.ContentLength);

        var result206 = await SongsEndpoints.StreamSongFileAsync(
            null, source, "aac", new FakePcmDecoder(), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var http206 = CreateHttpContext(range: "bytes=10-19");
        await result206.ExecuteAsync(http206);

        Assert.Equal(StatusCodes.Status206PartialContent, http206.Response.StatusCode);
        Assert.Equal("audio/mp4", http206.Response.ContentType);
        Assert.Equal("bytes", http206.Response.Headers.AcceptRanges);
        Assert.Equal("bytes 10-19/36", http206.Response.Headers.ContentRange);
        Assert.Equal(10, http206.Response.ContentLength);
        var body = ((MemoryStream)http206.Response.Body).ToArray();
        Assert.Equal("ABCDEFGHIJ"u8.ToArray(), body);
    }

    [LinuxFact]
    public async Task StreamSongFileAsync_skips_transcoding_when_lossy_source_is_at_or_below_requested_bitrate()
    {
        var source = Path.Combine(_root.FullName, "small.mp3");
        var originalBytes = "ORIGINAL-MP3-BYTES"u8.ToArray();
        await File.WriteAllBytesAsync(source, originalBytes);

        var countFile = Path.Combine(_root.FullName, "should-not-run.txt");
        var ffmpeg = WriteStubFfmpeg($"echo ran >> '{countFile}'");
        var service = CreateService(ffmpeg);

        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "opus", new FakePcmDecoder(), CancellationToken.None,
            bitrate: 128, sourceExtension: ".mp3", sourceBitrate: 128, transcodeCache: service);

        var http = CreateHttpContext();
        await result.ExecuteAsync(http);

        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.Equal("audio/mpeg", http.Response.ContentType);
        Assert.Equal("bytes", http.Response.Headers.AcceptRanges);
        Assert.Equal(originalBytes, ((MemoryStream)http.Response.Body).ToArray());
        Assert.False(File.Exists(countFile));
    }

    [LinuxFact]
    public async Task A_transcode_slower_than_the_wait_answers_busy_and_is_there_for_the_next_request()
    {
        var source = Path.Combine(_root.FullName, "long.flac");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        var releaseFile = Path.Combine(_root.FullName, "release-long");
        var ffmpeg = WriteStubFfmpeg(
            $"while [ ! -f '{releaseFile}' ]; do sleep 0.05; done\n" +
            "for last; do true; done\n" +
            "printf 'DONE' > \"$last\"");
        var service = CreateService(ffmpeg, maxWait: TimeSpan.FromMilliseconds(100));

        var first = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 320);
        Assert.Equal(TranscodeOutcome.Busy, first.Outcome);

        await File.WriteAllTextAsync(releaseFile, "go");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var next = first;
        while (next.Outcome == TranscodeOutcome.Busy && DateTime.UtcNow < deadline)
            next = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 320);
        Assert.Equal(TranscodeOutcome.Ok, next.Outcome);
    }

    [LinuxFact]
    public async Task Saturated_transcode_pool_returns_503_with_RetryAfter()
    {
        var source1 = Path.Combine(_root.FullName, "slow1.flac");
        var source2 = Path.Combine(_root.FullName, "slow2.flac");
        await File.WriteAllBytesAsync(source1, [1, 2, 3]);
        await File.WriteAllBytesAsync(source2, [4, 5, 6]);

        var startedFile = Path.Combine(_root.FullName, "started");
        var releaseFile = Path.Combine(_root.FullName, "release");
        var ffmpeg = WriteStubFfmpeg(
            $"touch '{startedFile}'\n" +
            $"while [ ! -f '{releaseFile}' ]; do sleep 0.05; done\n" +
            "for last; do true; done\n" +
            "printf 'DONE' > \"$last\"");

        var service = CreateService(ffmpeg, concurrency: 1, shareConcurrency: 1);

        var firstTask = service.GetOrTranscodeAsync(source1, StreamFormat.Opus, 192, DecodePool.Library);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(startedFile) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(File.Exists(startedFile));

        try
        {
            var busyResult = await SongsEndpoints.StreamSongFileAsync(
                null, source2, "opus", new FakePcmDecoder(), CancellationToken.None,
                bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
            var http = CreateHttpContext();
            await busyResult.ExecuteAsync(http);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);
            Assert.Equal("2", http.Response.Headers.RetryAfter.ToString());
        }
        finally
        {
            await File.WriteAllTextAsync(releaseFile, "go");
            var first = await firstTask;
            Assert.Equal(TranscodeOutcome.Ok, first.Outcome);
        }
    }

    [LinuxFact]
    public async Task Lru_eviction_removes_least_recently_used_entries_when_over_budget()
    {
        var s1 = Path.Combine(_root.FullName, "t1.flac");
        var s2 = Path.Combine(_root.FullName, "t2.flac");
        var s3 = Path.Combine(_root.FullName, "t3.flac");
        await File.WriteAllBytesAsync(s1, [1]);
        await File.WriteAllBytesAsync(s2, [2]);
        await File.WriteAllBytesAsync(s3, [3]);

        // Each transcoded file is 100 bytes; budget is 220 bytes (fits 2, evicts oldest on 3rd).
        var ffmpeg = WriteStubFfmpeg(
            "for last; do true; done\n" +
            "dd if=/dev/zero of=\"$last\" bs=100 count=1 2>/dev/null");
        var service = CreateService(ffmpeg, maxBytes: 220);

        var r1 = await service.GetOrTranscodeAsync(s1, StreamFormat.Opus, 192);
        await service.WaitForEvictionAsync();
        var r2 = await service.GetOrTranscodeAsync(s2, StreamFormat.Opus, 192);

        // Make r2 older than r1 so r2 is the least recently used.
        File.SetLastWriteTimeUtc(r2.FilePath!, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(r1.FilePath!, DateTime.UtcNow.AddMinutes(-1));

        var r3 = await service.GetOrTranscodeAsync(s3, StreamFormat.Opus, 192);
        await service.WaitForEvictionAsync();

        Assert.True(File.Exists(r3.FilePath));
        Assert.True(File.Exists(r1.FilePath));
        Assert.False(File.Exists(r2.FilePath));
    }

    [LinuxFact]
    public async Task GetOrTranscodeAsync_releases_slot_and_returns_before_slow_eviction_completes()
    {
        var s1 = Path.Combine(_root.FullName, "slot-1.flac");
        var s2 = Path.Combine(_root.FullName, "slot-2.flac");
        await File.WriteAllBytesAsync(s1, [1]);
        await File.WriteAllBytesAsync(s2, [2]);

        var evictionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEvictionToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var ffmpeg = WriteStubFfmpeg(
            "for last; do true; done\n" +
            "dd if=/dev/zero of=\"$last\" bs=100 count=1 2>/dev/null");

        // Single share slot and small budget so every transcode triggers eviction.
        var service = CreateService(
            ffmpeg,
            concurrency: 1,
            shareConcurrency: 1,
            maxBytes: 120,
            onBeforeEvictionScanAsync: async ct =>
            {
                evictionStarted.TrySetResult();
                await allowEvictionToFinish.Task.WaitAsync(ct);
            });

        var r1 = await service.GetOrTranscodeAsync(s1, StreamFormat.Opus, 192, DecodePool.Share);
        Assert.Equal(TranscodeOutcome.Ok, r1.Outcome);
        Assert.False(r1.FromCache);

        // Background eviction has started and is blocked on allowEvictionToFinish.
        await evictionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(allowEvictionToFinish.Task.IsCompleted);

        // The single DecodePool.Share slot must already be free while eviction is still blocked.
        var r2 = await service.GetOrTranscodeAsync(s2, StreamFormat.Opus, 192, DecodePool.Share);
        Assert.Equal(TranscodeOutcome.Ok, r2.Outcome);
        Assert.False(r2.FromCache);
        Assert.True(File.Exists(r2.FilePath));

        allowEvictionToFinish.TrySetResult();
        await service.WaitForEvictionAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [LinuxFact]
    public async Task Writes_during_active_eviction_coalesce_into_one_follow_up_pass_within_budget()
    {
        var s1 = Path.Combine(_root.FullName, "coalesce-1.flac");
        var s2 = Path.Combine(_root.FullName, "coalesce-2.flac");
        var s3 = Path.Combine(_root.FullName, "coalesce-3.flac");
        await File.WriteAllBytesAsync(s1, [1]);
        await File.WriteAllBytesAsync(s2, [2]);
        await File.WriteAllBytesAsync(s3, [3]);

        int passCount = 0;
        var pass1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePass1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var ffmpeg = WriteStubFfmpeg(
            "for last; do true; done\n" +
            "dd if=/dev/zero of=\"$last\" bs=100 count=1 2>/dev/null");

        // Budget fits 2 files (220 bytes); 3 files (300 bytes) must evict down to <= 220 bytes.
        var service = CreateService(
            ffmpeg,
            maxBytes: 220,
            onBeforeEvictionScanAsync: async ct =>
            {
                if (Interlocked.Increment(ref passCount) == 1)
                {
                    pass1Started.TrySetResult();
                    await releasePass1.Task.WaitAsync(ct);
                }
            });

        var r1 = await service.GetOrTranscodeAsync(s1, StreamFormat.Opus, 192);
        Assert.Equal(TranscodeOutcome.Ok, r1.Outcome);
        await pass1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Backdate r1 so it is the oldest entry once pass 2 runs.
        File.SetLastWriteTimeUtc(r1.FilePath!, DateTime.UtcNow.AddMinutes(-10));

        // Two writes finish while pass 1 is still active; they must coalesce into ONE follow-up pass.
        var r2 = await service.GetOrTranscodeAsync(s2, StreamFormat.Opus, 192);
        var r3 = await service.GetOrTranscodeAsync(s3, StreamFormat.Opus, 192);
        Assert.Equal(TranscodeOutcome.Ok, r2.Outcome);
        Assert.Equal(TranscodeOutcome.Ok, r3.Outcome);

        releasePass1.TrySetResult();
        await service.WaitForEvictionAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, passCount);
        Assert.True(File.Exists(r2.FilePath));
        Assert.True(File.Exists(r3.FilePath));
        Assert.False(File.Exists(r1.FilePath));

        long totalBytes = Directory.EnumerateFiles(_cacheDir, "*", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length);
        Assert.True(totalBytes <= 220, $"Expected cache bytes <= 220, got {totalBytes}");
    }

    [LinuxFact]
    public async Task Cache_hits_within_throttle_window_do_not_repeatedly_mutate_LastWriteTimeUtc()
    {
        var source = Path.Combine(_root.FullName, "seek-track.flac");
        await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);

        var ffmpeg = WriteStubFfmpeg(
            "for last; do true; done\n" +
            "printf 'FAKE-AAC-STREAM' > \"$last\"");

        var service = CreateService(ffmpeg, lruTouchCooldown: TimeSpan.FromMinutes(1));

        var initial = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 192);
        Assert.Equal(TranscodeOutcome.Ok, initial.Outcome);
        Assert.False(initial.FromCache);

        // Backdate past the cooldown so the first hit updates LastWriteTimeUtc.
        var staleTimestamp = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(initial.FilePath!, staleTimestamp);

        var hit1 = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 192);
        Assert.True(hit1.FromCache);
        var touchedTimestamp = File.GetLastWriteTimeUtc(initial.FilePath!);
        Assert.True(touchedTimestamp > staleTimestamp);

        // Wait briefly so a subsequent write would produce a distinct timestamp, then hit repeatedly.
        await Task.Delay(50);

        var hit2 = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 192);
        var hit3 = await service.GetOrTranscodeAsync(source, StreamFormat.Aac, 192);
        Assert.True(hit2.FromCache);
        Assert.True(hit3.FromCache);

        Assert.Equal(touchedTimestamp, File.GetLastWriteTimeUtc(initial.FilePath!));
    }

    [Fact]
    public async Task Missing_ffmpeg_returns_503_and_leaves_no_corrupt_cache_file()
    {
        var source = Path.Combine(_root.FullName, "track.flac");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);

        var service = CreateService(Path.Combine(_root.FullName, "nonexistent-ffmpeg-binary"));

        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "aac", new FakePcmDecoder(), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", transcodeCache: service);
        var http = CreateHttpContext();
        await result.ExecuteAsync(http);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);
        if (Directory.Exists(_cacheDir))
            Assert.Empty(Directory.EnumerateFiles(_cacheDir, "*", SearchOption.AllDirectories));
    }

    [LinuxFact]
    public async Task StreamSharedSong_accepts_format_and_bitrate_and_uses_share_pool()
    {
        var audio = Path.Combine(_root.FullName, "shared.flac");
        await File.WriteAllBytesAsync(audio, [1, 2, 3, 4]);

        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Songs.Add(new SongMetadata
            {
                Id = 42,
                OwnerUserId = TestUsers.OwnerId,
                SourcePath = audio,
                FileSizeBytes = 4,
                FileName = "shared.flac",
                Extension = ".flac",
                Bitrate = 1000,
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                Title = "Shared Track",
            });
            seed.SongShares.Add(new SongShare
            {
                Id = 1,
                OwnerUserId = TestUsers.OwnerId,
                SongId = 42,
                Scope = ShareScope.Song,
                Token = "share-tok",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var held = Path.Combine(_root.FullName, "held.flac");
        await File.WriteAllBytesAsync(held, [5]);
        var startedFile = Path.Combine(_root.FullName, "started");
        var releaseFile = Path.Combine(_root.FullName, "release");
        var ffmpeg = WriteStubFfmpeg(
            $"case \"$*\" in *held.flac*) touch '{startedFile}'; while [ ! -f '{releaseFile}' ]; do sleep 0.05; done;; esac\n" +
            "for last; do true; done\n" +
            "printf 'OPUS-SHARED-DATA' > \"$last\"");
        var service = CreateService(ffmpeg, concurrency: 1, shareConcurrency: 1);

        // The library pool's only slot stays taken, so the shared song can only get through its own pool.
        var libraryTask = service.GetOrTranscodeAsync(held, StreamFormat.Opus, 192, DecodePool.Library);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(startedFile) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(File.Exists(startedFile));

        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(user: null));
        var result = await SharesEndpoints.StreamSharedSong(
            "share-tok", 42, "opus", db, new FakePcmDecoder(), CancellationToken.None,
            bitrate: 192, transcodeCache: service);
        var http = CreateHttpContext();
        await result.ExecuteAsync(http);

        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.Equal("audio/ogg", http.Response.ContentType);
        Assert.Equal("OPUS-SHARED-DATA"u8.ToArray(), ((MemoryStream)http.Response.Body).ToArray());

        await File.WriteAllTextAsync(releaseFile, "go");
        Assert.Equal(TranscodeOutcome.Ok, (await libraryTask).Outcome);
    }
}
