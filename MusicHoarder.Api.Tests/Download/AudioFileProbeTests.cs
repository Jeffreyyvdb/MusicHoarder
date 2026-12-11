using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Download;

public class AudioFileProbeTests
{
    private const string Path = "/library/Artist/Album/01 Song.opus";

    [Fact]
    public async Task Fallback_AcceptsAFileTagLibCannotReadWhenFfprobeCan()
    {
        var probe = Fallback(primary: null, fallback: new AudioProbeResult(181_000));

        Assert.Equal(new AudioProbeResult(181_000), await probe.ProbeAsync(Path));
    }

    [Fact]
    public async Task Fallback_RejectsAFileNeitherCanRead()
    {
        var probe = Fallback(primary: null, fallback: null);

        Assert.Null(await probe.ProbeAsync(Path));
    }

    [Fact]
    public async Task Fallback_RejectsAZeroDurationFromFfprobe()
    {
        var probe = Fallback(primary: null, fallback: new AudioProbeResult(0));

        Assert.Null(await probe.ProbeAsync(Path));
    }

    [Fact]
    public async Task Fallback_DoesNotRunFfprobeWhenTagLibReadsTheFile()
    {
        var fallbackCalls = 0;
        var probe = new FallbackAudioFileProbe(
            new FakeProbe(_ => new AudioProbeResult(200_000)),
            new FakeProbe(_ => { fallbackCalls++; return new AudioProbeResult(1); }),
            NullLogger<FallbackAudioFileProbe>.Instance);

        Assert.Equal(new AudioProbeResult(200_000), await probe.ProbeAsync(Path));
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task Fallback_PropagatesCancellation_WithoutCallingFallback()
    {
        var fallbackCalls = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var probe = new FallbackAudioFileProbe(
            new AsyncFakeProbe((_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<AudioProbeResult?>(null);
            }),
            new FakeProbe(_ => { fallbackCalls++; return new AudioProbeResult(180_000); }),
            NullLogger<FallbackAudioFileProbe>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(Path, cts.Token));
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task TagLib_HonorsCancellationToken()
    {
        var probe = new TagLibAudioFileProbe(NullLogger<TagLibAudioFileProbe>.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(Path, cts.Token));
    }

    [Fact]
    public async Task Ffprobe_ReadsJsonAsynchronously_FromProcessOutput()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = FfprobeStub.Create("""
            #!/bin/sh
            printf '{"streams":[{"codec_type":"audio","duration":"181.5"}],"format":{"duration":"181.5"}}'
            """);
        var probe = new FfprobeAudioFileProbe(stub.Options, NullLogger<FfprobeAudioFileProbe>.Instance);

        var result = await probe.ProbeAsync(Path);

        Assert.Equal(new AudioProbeResult(181_500), result);
    }

    [Fact]
    public async Task Ffprobe_KillsProcessAndReturnsNull_OnTimeout()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = FfprobeStub.Create("""
            #!/bin/sh
            sleep 30
            """);
        var probe = new FfprobeAudioFileProbe(stub.Options, NullLogger<FfprobeAudioFileProbe>.Instance)
        {
            ProbeTimeout = TimeSpan.FromMilliseconds(200),
        };

        var sw = Stopwatch.StartNew();
        var result = await probe.ProbeAsync(Path);
        sw.Stop();

        Assert.Null(result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected quick timeout, took {sw.Elapsed}");
    }

    [Fact]
    public async Task Ffprobe_KillsProcessAndCancelsPromptly_WhenCancelled()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = FfprobeStub.Create("""
            #!/bin/sh
            sleep 30
            """);
        var probe = new FfprobeAudioFileProbe(stub.Options, NullLogger<FfprobeAudioFileProbe>.Instance)
        {
            ProbeTimeout = TimeSpan.FromSeconds(10),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(Path, cts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt cancellation, took {sw.Elapsed}");
    }

    [Fact]
    public void Ffprobe_ReadsTheAudioStreamDuration()
    {
        const string json = """
            {"streams":[{"codec_type":"audio","duration":"181.493500"}],"format":{"duration":"181.500000"}}
            """;

        Assert.Equal(new AudioProbeResult(181_494), FfprobeAudioFileProbe.ResultFromProbe(json));
    }

    [Fact]
    public void Ffprobe_FallsBackToTheContainerDurationWhenTheStreamHasNone()
    {
        const string json = """{"streams":[{"codec_type":"audio"}],"format":{"duration":"95.25"}}""";

        Assert.Equal(new AudioProbeResult(95_250), FfprobeAudioFileProbe.ResultFromProbe(json));
    }

    [Theory]
    // No audio stream (ffprobe answers an empty list for a non-audio file under -select_streams a:0).
    [InlineData("""{"streams":[],"format":{"duration":"12.0"}}""")]
    [InlineData("""{"streams":[{"codec_type":"video","duration":"12.0"}]}""")]
    // No or implausible duration.
    [InlineData("""{"streams":[{"codec_type":"audio"}]}""")]
    [InlineData("""{"streams":[{"codec_type":"audio","duration":"0.000000"}]}""")]
    [InlineData("""{"streams":[{"codec_type":"audio","duration":"N/A"}]}""")]
    [InlineData("""{"streams":[{"codec_type":"audio","duration":"999999.0"}]}""")]
    // ffprobe failed and wrote nothing usable.
    [InlineData("{}")]
    [InlineData("")]
    public void Ffprobe_RejectsOutputThatIsNotPlausibleAudio(string json)
    {
        Assert.Null(FfprobeAudioFileProbe.ResultFromProbe(json));
    }

    private static FallbackAudioFileProbe Fallback(AudioProbeResult? primary, AudioProbeResult? fallback) =>
        new(new FakeProbe(_ => primary), new FakeProbe(_ => fallback), NullLogger<FallbackAudioFileProbe>.Instance);

    private sealed class FakeProbe(Func<string, AudioProbeResult?> probe) : IAudioFileProbe
    {
        public Task<AudioProbeResult?> ProbeAsync(string path, CancellationToken ct = default)
            => Task.FromResult(probe(path));
    }

    private sealed class AsyncFakeProbe(Func<string, CancellationToken, Task<AudioProbeResult?>> probe) : IAudioFileProbe
    {
        public Task<AudioProbeResult?> ProbeAsync(string path, CancellationToken ct = default) => probe(path, ct);
    }

    private sealed class FfprobeStub : IDisposable
    {
        private readonly string _dir;

        public IOptions<MusicEnricherOptions> Options { get; }

        private FfprobeStub(string dir, IOptions<MusicEnricherOptions> options)
        {
            _dir = dir;
            Options = options;
        }

        public static FfprobeStub Create(string scriptContent)
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mh-ffprobe-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var ffprobePath = System.IO.Path.Combine(dir, "ffprobe");
            File.WriteAllText(ffprobePath, scriptContent.Replace("\r\n", "\n"));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    ffprobePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                FfmpegPath = System.IO.Path.Combine(dir, "ffmpeg"),
            });
            return new FfprobeStub(dir, options);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch (IOException) { }
        }
    }
}
