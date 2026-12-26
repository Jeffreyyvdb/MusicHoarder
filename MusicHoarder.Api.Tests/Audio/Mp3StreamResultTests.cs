using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Audio;

/// <summary>
/// Streaming CBR MP3 transcoding (<c>?format=mp3&amp;bitrate=...</c>): streams encoded frames as
/// ffmpeg writes them with an exact upfront <c>Content-Length</c>, promotes completed files into
/// <see cref="TranscodeCacheService"/>, aborts on mid-stream failure, and supports seek-ahead.
/// </summary>
public sealed class Mp3StreamResultTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mh-mp3stream-");
    private readonly string _cacheDir;
    private readonly List<TranscodeCacheService> _services = [];

    public Mp3StreamResultTests()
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
        TimeSpan? liveAbandonAfter = null)
    {
        var service = new TranscodeCacheService(
            _cacheDir,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                FfmpegPath = ffmpegPath,
                StreamDecodeConcurrency = concurrency,
                ShareStreamDecodeConcurrency = shareConcurrency,
                TranscodeCacheMaxBytes = 64 * 1024 * 1024,
            }),
            NullLogger<TranscodeCacheService>.Instance)
        {
            LiveAbandonAfter = liveAbandonAfter ?? TimeSpan.FromSeconds(5),
        };
        _services.Add(service);
        return service;
    }

    private sealed class AbortRecorder : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private sealed record Served(int Status, IHeaderDictionary Headers, byte[] Body, bool Aborted);

    private static async Task<Served> ServeAsync(
        IResult result, string method = "GET", string? range = null, string? ifRange = null, CancellationToken ct = default)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var body = new MemoryStream();
        http.Request.Method = method;
        http.Response.Body = body;
        var lifetime = new AbortRecorder { RequestAborted = ct };
        http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        if (range is not null)
            http.Request.Headers.Range = range;
        if (ifRange is not null)
            http.Request.Headers.IfRange = ifRange;

        await result.ExecuteAsync(http);
        return new Served(http.Response.StatusCode, http.Response.Headers, body.ToArray(), lifetime.Aborted);
    }

    [Theory]
    [InlineData(128, 384)]
    [InlineData(192, 576)]
    [InlineData(256, 768)]
    [InlineData(320, 960)]
    public void Frame_size_and_silent_frame_match_48kHz_cbr_spec(int bitrate, int expectedFrameBytes)
    {
        Assert.Equal(expectedFrameBytes, Mp3StreamResult.FrameBytes(bitrate));
        var frame = Mp3StreamResult.SilentFrame(bitrate);
        Assert.Equal(expectedFrameBytes, frame.Length);
        Assert.Equal(0xFF, frame[0]);
        Assert.Equal(0xFB, frame[1]);
    }

    [Fact]
    public async Task Head_request_returns_exact_length_and_etag_without_starting_ffmpeg()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "song.flac");
        await File.WriteAllBytesAsync(source, new byte[1024]);
        var marker = Path.Combine(_root.FullName, "ran.txt");
        var service = CreateService(WriteStubFfmpeg($"echo ran > '{marker}'"));

        const long frames = 48_000 * 10;
        var expectedLength = Mp3StreamResult.ByteLength(frames, 192);
        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: frames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);

        var served = await ServeAsync(result, method: HttpMethods.Head);

        Assert.Equal(StatusCodes.Status200OK, served.Status);
        Assert.Equal("audio/mpeg", served.Headers.ContentType);
        Assert.Equal("bytes", served.Headers.AcceptRanges);
        Assert.Equal(expectedLength, served.Headers.ContentLength);
        Assert.Equal(service.GetMp3ETag(source, 192), served.Headers.ETag.ToString());
        Assert.Empty(served.Body);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Live_stream_delivers_first_bytes_before_ffmpeg_finishes_and_promotes_to_cache()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "track.flac");
        await File.WriteAllBytesAsync(source, new byte[2048]);
        var countFile = Path.Combine(_root.FullName, "count.txt");
        var releaseFile = Path.Combine(_root.FullName, "release.flag");

        // 10 frames @ 192 kbps = 5,760 bytes. Emit first 2 frames immediately, then wait for releaseFile.
        const long sampleFrames = 1152 * 9 - Mp3StreamResult.EncoderDelaySamples + 1;
        var frameBytes = Mp3StreamResult.FrameBytes(192);
        var expectedLength = Mp3StreamResult.ByteLength(sampleFrames, 192);
        Assert.Equal(10 * frameBytes, expectedLength);

        var ffmpeg = WriteStubFfmpeg(
            $"echo x >> '{countFile}'\n" +
            $"head -c {2 * frameBytes} /dev/zero | tr '\\000' 'A'\n" +
            $"while [ ! -f '{releaseFile}' ]; do sleep 0.02; done\n" +
            $"head -c {8 * frameBytes} /dev/zero | tr '\\000' 'B'");

        var service = CreateService(ffmpeg);

        // Request only the first 2 frames: must complete BEFORE releaseFile is created!
        var firstRangeResult = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);

        var rangeServed = await ServeAsync(firstRangeResult, range: $"bytes=0-{2 * frameBytes - 1}");

        Assert.Equal(StatusCodes.Status206PartialContent, rangeServed.Status);
        Assert.Equal($"bytes 0-{2 * frameBytes - 1}/{expectedLength}", rangeServed.Headers.ContentRange);
        Assert.Equal(2 * frameBytes, rangeServed.Body.Length);
        Assert.All(rangeServed.Body, b => Assert.Equal((byte)'A', b));
        Assert.False(rangeServed.Aborted);

        // Meanwhile a full-body reader joins the SAME running encode (single-flight).
        var fullResult = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var fullTask = ServeAsync(fullResult);
        // Let the second reader open and start waiting on frame 2 before releasing the encode.
        await Task.Delay(50);

        await File.WriteAllTextAsync(releaseFile, "go");
        var fullServed = await fullTask;

        Assert.Equal(StatusCodes.Status200OK, fullServed.Status);
        Assert.Equal(expectedLength, fullServed.Body.Length);
        Assert.All(fullServed.Body[..(2 * frameBytes)], b => Assert.Equal((byte)'A', b));
        Assert.All(fullServed.Body[(2 * frameBytes)..], b => Assert.Equal((byte)'B', b));
        Assert.False(fullServed.Aborted);

        // Wait briefly for promotion to complete, then verify repeat request hits cache with 0 new spawns.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (service.TryGetCachedMp3(source, 192) is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        var cached = service.TryGetCachedMp3(source, 192);
        Assert.NotNull(cached);
        Assert.Equal(rangeServed.Headers.ETag.ToString(), cached!.ETag);

        var repeatResult = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var repeatServed = await ServeAsync(repeatResult, range: $"bytes={2 * frameBytes}-{3 * frameBytes - 1}");

        Assert.Equal(StatusCodes.Status206PartialContent, repeatServed.Status);
        Assert.Equal(frameBytes, repeatServed.Body.Length);
        Assert.All(repeatServed.Body, b => Assert.Equal((byte)'B', b));
        Assert.Single(await File.ReadAllLinesAsync(countFile));
    }

    [Fact]
    public async Task Failed_live_encode_aborts_response_and_does_not_cache_partial_file()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "broken.flac");
        await File.WriteAllBytesAsync(source, new byte[1024]);

        // Declare 100 frames (~2.4 s), emit 1 frame and fail with exit code 1.
        const long sampleFrames = 1152 * 99 - Mp3StreamResult.EncoderDelaySamples + 1;
        var frameBytes = Mp3StreamResult.FrameBytes(192);
        var ffmpeg = WriteStubFfmpeg($"head -c {frameBytes} /dev/zero; exit 1");
        var service = CreateService(ffmpeg);

        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);

        var served = await ServeAsync(result);

        Assert.True(served.Aborted);
        Assert.True(served.Body.Length < Mp3StreamResult.ByteLength(sampleFrames, 192));
        Assert.Null(service.TryGetCachedMp3(source, 192));
    }

    [Fact]
    public async Task Missing_ffmpeg_and_range_past_end_return_clean_status_codes()
    {
        var source = Path.Combine(_root.FullName, "song.flac");
        await File.WriteAllBytesAsync(source, new byte[1024]);
        var service = CreateService(Path.Combine(_root.FullName, "does-not-exist-ffmpeg"));

        const long sampleFrames = 48_000 * 5;
        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);

        var unavailable = await ServeAsync(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.Status);
        Assert.False(unavailable.Headers.ContainsKey("ETag"));

        var badRange = await ServeAsync(result, range: "bytes=999999999-");
        Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, badRange.Status);
    }

    [Fact]
    public async Task Busy_pool_returns_503_with_retry_after_without_committing_audio_headers()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var sourceA = Path.Combine(_root.FullName, "a.flac");
        var sourceB = Path.Combine(_root.FullName, "b.flac");
        await File.WriteAllBytesAsync(sourceA, new byte[1024]);
        await File.WriteAllBytesAsync(sourceB, new byte[1024]);
        var startedFile = Path.Combine(_root.FullName, "busy-started.flag");
        var releaseFile = Path.Combine(_root.FullName, "release-busy.flag");

        const long sampleFrames = 1152 * 9 - Mp3StreamResult.EncoderDelaySamples + 1;
        var frameBytes = Mp3StreamResult.FrameBytes(192);
        var ffmpeg = WriteStubFfmpeg(
            $"echo started > '{startedFile}'\n" +
            $"head -c {frameBytes} /dev/zero\n" +
            $"while [ ! -f '{releaseFile}' ]; do sleep 0.02; done\n" +
            $"head -c {9 * frameBytes} /dev/zero");
        var service = CreateService(ffmpeg, concurrency: 1);

        // Occupy the single decode slot with sourceA and wait deterministically until ffmpeg has started.
        var resA = await SongsEndpoints.StreamSongFileAsync(
            null, sourceA, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var taskA = ServeAsync(resA);

        var startDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(startedFile) && DateTime.UtcNow < startDeadline)
            await Task.Delay(15);
        Assert.True(File.Exists(startedFile));

        var resB = new Mp3StreamResult(sourceB, sampleFrames, 192, service, DecodePool.Library)
        {
            MaxWait = TimeSpan.FromMilliseconds(80),
        };
        var servedB = await ServeAsync(resB);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, servedB.Status);
        Assert.Equal("2", servedB.Headers.RetryAfter.ToString());
        Assert.False(servedB.Headers.ContainsKey("ETag"));

        await File.WriteAllTextAsync(releaseFile, "go");
        var servedA = await taskA;
        Assert.Equal(StatusCodes.Status200OK, servedA.Status);
        Assert.False(servedA.Aborted);
    }

    [Fact]
    public async Task Abandoned_live_encode_cancels_and_removes_temp_file_after_idle_timeout()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "long.flac");
        await File.WriteAllBytesAsync(source, new byte[1024]);
        var startedFile = Path.Combine(_root.FullName, "started.flag");

        const long sampleFrames = 48_000 * 120;
        var frameBytes = Mp3StreamResult.FrameBytes(192);
        var ffmpeg = WriteStubFfmpeg(
            $"echo started > '{startedFile}'\n" +
            $"head -c {frameBytes} /dev/zero\n" +
            "exec sleep 30");
        var service = CreateService(ffmpeg, concurrency: 1, liveAbandonAfter: TimeSpan.FromMilliseconds(100));

        // Read just frame 0 and disconnect; no second reader follows.
        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var served = await ServeAsync(result, range: $"bytes=0-{frameBytes - 1}");
        Assert.Equal(StatusCodes.Status206PartialContent, served.Status);
        Assert.Equal(frameBytes, served.Body.Length);
        Assert.True(File.Exists(startedFile));

        // After the abandon window, the slot must be freed and no .tmp file may remain.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Directory.Exists(_cacheDir)
            && Directory.EnumerateFiles(_cacheDir, "*.tmp*", SearchOption.AllDirectories).Any()
            && DateTime.UtcNow < deadline)
        {
            await Task.Delay(30);
        }

        Assert.Empty(Directory.EnumerateFiles(_cacheDir, "*.tmp*", SearchOption.AllDirectories));
        Assert.Null(service.TryGetCachedMp3(source, 192));
    }

    [Fact]
    public async Task Concurrent_cold_requests_share_one_ffmpeg_spawn_and_if_range_mismatch_serves_200()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "cold.flac");
        await File.WriteAllBytesAsync(source, new byte[2048]);
        var countFile = Path.Combine(_root.FullName, "cold-count.txt");

        const long sampleFrames = 1152 * 9 - Mp3StreamResult.EncoderDelaySamples + 1;
        var frameBytes = Mp3StreamResult.FrameBytes(192);
        var expectedLength = Mp3StreamResult.ByteLength(sampleFrames, 192);
        var ffmpeg = WriteStubFfmpeg(
            $"echo x >> '{countFile}'\n" +
            "sleep 0.05\n" +
            $"head -c {expectedLength} /dev/zero | tr '\\000' 'C'");
        var service = CreateService(ffmpeg, concurrency: 4);

        var res1 = new Mp3StreamResult(source, sampleFrames, 192, service);
        var res2 = new Mp3StreamResult(source, sampleFrames, 192, service);
        var res3 = new Mp3StreamResult(source, sampleFrames, 192, service);

        var served = await Task.WhenAll(
            ServeAsync(res1, range: $"bytes=0-{frameBytes - 1}"),
            ServeAsync(res2, range: $"bytes=0-{frameBytes - 1}", ifRange: "\"stale-etag\""),
            ServeAsync(res3));

        Assert.Equal(StatusCodes.Status206PartialContent, served[0].Status);
        Assert.Equal(frameBytes, served[0].Body.Length);
        Assert.Equal(StatusCodes.Status200OK, served[1].Status);
        Assert.Equal(expectedLength, served[1].Body.Length);
        Assert.Equal(StatusCodes.Status200OK, served[2].Status);
        Assert.Equal(expectedLength, served[2].Body.Length);
        Assert.Single(await File.ReadAllLinesAsync(countFile));
    }

    [Fact]
    public async Task Zero_byte_ffmpeg_output_on_short_track_aborts_and_does_not_cache_silence()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "tiny.flac");
        await File.WriteAllBytesAsync(source, new byte[512]);
        // 5 frames (well below MaxPaddingFrames = 42): exit 0 with 0 bytes must still fail.
        const long sampleFrames = 1152 * 4 - Mp3StreamResult.EncoderDelaySamples + 1;
        var ffmpeg = WriteStubFfmpeg("exit 0");
        var service = CreateService(ffmpeg);

        var result = new Mp3StreamResult(source, sampleFrames, 192, service);
        var served = await ServeAsync(result);

        Assert.True(served.Aborted);
        Assert.Empty(served.Body);
        Assert.Null(service.TryGetCachedMp3(source, 192));
    }

    [Fact]
    public async Task Seek_ahead_serves_far_range_pads_short_tail_and_releases_slot_promptly()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var source = Path.Combine(_root.FullName, "mix.flac");
        await File.WriteAllBytesAsync(source, new byte[2048]);
        var releaseFile = Path.Combine(_root.FullName, "release-seek.flag");

        // 120 s track @ 192 kbps = 2,880,576 bytes (> 30 s seek-ahead threshold of 720,000 bytes).
        const long sampleFrames = 48_000 * 120;
        var frameBytes = Mp3StreamResult.FrameBytes(192);
        var totalFrames = Mp3StreamResult.FrameCount(sampleFrames);
        var totalBytes = totalFrames * frameBytes;
        // Seek near the end (4 frames left) where stub emits only 3 frames -> 1 frame silent padding!
        var seekStart = totalBytes - 4 * frameBytes;
        var seekLen = 4 * frameBytes;

        // If invoked with -ss (seek-ahead), emit preroll + 3 frames (1 frame short of EOF); otherwise stall on releaseFile.
        var ffmpeg = WriteStubFfmpeg(
            "case \"$*\" in\n" +
            $"  *-ss*) head -c {(Mp3StreamResult.SeekPrerollFrames + 3) * frameBytes} /dev/zero | tr '\\000' 'S' ;;\n" +
            $"  *) head -c {frameBytes} /dev/zero | tr '\\000' 'M'; while [ ! -f '{releaseFile}' ]; do sleep 0.02; done; head -c {(totalFrames - 1) * frameBytes} /dev/zero | tr '\\000' 'M' ;;\n" +
            "esac");
        var service = CreateService(ffmpeg, concurrency: 2);

        // Start main encode via initial range 0..frameBytes-1.
        var initial = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var initServed = await ServeAsync(initial, range: $"bytes=0-{frameBytes - 1}");
        Assert.Equal(StatusCodes.Status206PartialContent, initServed.Status);
        Assert.All(initServed.Body, b => Assert.Equal((byte)'M', b));

        // Seek near EOF BEFORE releaseFile exists: completes immediately, pads final frame with SilentFrame.
        var seekResult = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", new FakePcmDecoder(frames: sampleFrames), CancellationToken.None,
            bitrate: 192, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var seekServed = await ServeAsync(seekResult, range: $"bytes={seekStart}-{totalBytes - 1}");

        Assert.Equal(StatusCodes.Status206PartialContent, seekServed.Status);
        Assert.False(seekServed.Aborted);
        Assert.Equal(seekLen, seekServed.Body.Length);
        Assert.All(seekServed.Body[..(3 * frameBytes)], b => Assert.Equal((byte)'S', b));
        Assert.Equal(Mp3StreamResult.SilentFrame(192), seekServed.Body[(3 * frameBytes)..]);

        // Even while slot 1 is still held by mix.flac's paused main encode, slot 2 was released promptly
        // by the seek-ahead encode, so another song can stream immediately with a short wait.
        var other = Path.Combine(_root.FullName, "other.flac");
        await File.WriteAllBytesAsync(other, new byte[1024]);
        var otherFrames = 1152L * 4 - Mp3StreamResult.EncoderDelaySamples + 1;
        var otherRes = new Mp3StreamResult(other, otherFrames, 192, service)
        {
            MaxWait = TimeSpan.FromSeconds(1),
        };
        var otherServed = await ServeAsync(otherRes, range: $"bytes=0-{frameBytes - 1}");
        Assert.Equal(StatusCodes.Status206PartialContent, otherServed.Status);
        Assert.Equal(frameBytes, otherServed.Body.Length);

        await File.WriteAllTextAsync(releaseFile, "go");
    }

    // ── Real ffmpeg tests ─────────────────────────────────────────────────────

    private sealed class ProbeDecoder(IPcmSource source) : IPcmDecoder
    {
        public Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct) =>
            source.CountFramesAsync(path, pool, ct);

        public Task<Stream?> OpenAsync(DecodeRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private string CreateTestAudio(string fileName, params string[] encodeArgs)
    {
        var path = Path.Combine(_root.FullName, fileName);
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[]
                 {
                     "-nostdin", "-v", "error", "-y",
                     "-f", "lavfi", "-i", "sine=frequency=331:duration=4",
                     "-f", "lavfi", "-i", "anoisesrc=d=4:a=0.05:c=pink:seed=7",
                     "-filter_complex", "[0][1]amix=2,aformat=channel_layouts=stereo",
                 })
            psi.ArgumentList.Add(arg);
        foreach (var arg in encodeArgs)
            psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add(path);

        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    [FfmpegTheory]
    [InlineData(128)]
    [InlineData(192)]
    [InlineData(256)]
    [InlineData(320)]
    public async Task Real_ffmpeg_live_mp3_matches_declared_length_and_caches_exact_bytes(int bitrate)
    {
        var source = CreateTestAudio($"tone-{bitrate}.flac", "-ar", "44100", "-c:a", "flac");
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            StreamDecodeConcurrency = 4,
            TranscodeCacheMaxBytes = 64 * 1024 * 1024,
        });
        var decoder = new ProbeDecoder(new FfmpegPcmDecoder(opts, NullLogger<FfmpegPcmDecoder>.Instance));
        var service = new TranscodeCacheService(_cacheDir, opts, NullLogger<TranscodeCacheService>.Instance);
        _services.Add(service);

        var frames = await decoder.CountFramesAsync(source, DecodePool.Library, CancellationToken.None);
        Assert.NotNull(frames);
        var expectedLength = Mp3StreamResult.ByteLength(frames!.Value, bitrate);

        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", decoder, CancellationToken.None,
            bitrate: bitrate, sourceExtension: ".flac", sourceBitrate: 1000, transcodeCache: service);
        var served = await ServeAsync(result);

        Assert.Equal(StatusCodes.Status200OK, served.Status);
        Assert.False(served.Aborted);
        Assert.Equal(expectedLength, served.Body.Length);
        Assert.Equal(0xFF, served.Body[0]);
        Assert.Equal(0xFB, served.Body[1]);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (service.TryGetCachedMp3(source, bitrate) is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        var cached = service.TryGetCachedMp3(source, bitrate);
        Assert.NotNull(cached);
        var onDisk = await File.ReadAllBytesAsync(cached!.FilePath!);
        Assert.Equal(served.Body, onDisk);
    }

    [FfmpegFact]
    public async Task Real_ffmpeg_live_mp3_works_for_opus_source_and_mid_file_range()
    {
        var source = CreateTestAudio("tone.opus", "-c:a", "libopus", "-b:a", "128k");
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            StreamDecodeConcurrency = 4,
            TranscodeCacheMaxBytes = 64 * 1024 * 1024,
        });
        var decoder = new ProbeDecoder(new FfmpegPcmDecoder(opts, NullLogger<FfmpegPcmDecoder>.Instance));
        var service = new TranscodeCacheService(_cacheDir, opts, NullLogger<TranscodeCacheService>.Instance);
        _services.Add(service);

        var frames = await decoder.CountFramesAsync(source, DecodePool.Library, CancellationToken.None);
        Assert.NotNull(frames);
        var expectedLength = Mp3StreamResult.ByteLength(frames!.Value, 192);
        var midStart = expectedLength / 2;
        var midEnd = Math.Min(expectedLength - 1, midStart + 4095);

        var result = await SongsEndpoints.StreamSongFileAsync(
            null, source, "mp3", decoder, CancellationToken.None,
            bitrate: 192, sourceExtension: ".opus", sourceBitrate: 320, transcodeCache: service);
        var served = await ServeAsync(result, range: $"bytes={midStart}-{midEnd}");

        Assert.Equal(StatusCodes.Status206PartialContent, served.Status);
        Assert.False(served.Aborted);
        Assert.Equal($"bytes {midStart}-{midEnd}/{expectedLength}", served.Headers.ContentRange);
        Assert.Equal(midEnd - midStart + 1, served.Body.Length);
    }
}
