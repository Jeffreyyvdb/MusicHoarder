using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

public class AudioFileProbeTests
{
    private const string Path = "/library/Artist/Album/01 Song.opus";

    [Fact]
    public void Fallback_AcceptsAFileTagLibCannotReadWhenFfprobeCan()
    {
        var probe = Fallback(primary: null, fallback: new AudioProbeResult(181_000));

        Assert.Equal(new AudioProbeResult(181_000), probe.Probe(Path));
    }

    [Fact]
    public void Fallback_RejectsAFileNeitherCanRead()
    {
        var probe = Fallback(primary: null, fallback: null);

        Assert.Null(probe.Probe(Path));
    }

    [Fact]
    public void Fallback_RejectsAZeroDurationFromFfprobe()
    {
        var probe = Fallback(primary: null, fallback: new AudioProbeResult(0));

        Assert.Null(probe.Probe(Path));
    }

    [Fact]
    public void Fallback_DoesNotRunFfprobeWhenTagLibReadsTheFile()
    {
        var fallbackCalls = 0;
        var probe = new FallbackAudioFileProbe(
            new FakeProbe(_ => new AudioProbeResult(200_000)),
            new FakeProbe(_ => { fallbackCalls++; return new AudioProbeResult(1); }),
            NullLogger<FallbackAudioFileProbe>.Instance);

        Assert.Equal(new AudioProbeResult(200_000), probe.Probe(Path));
        Assert.Equal(0, fallbackCalls);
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
        public AudioProbeResult? Probe(string path) => probe(path);
    }
}
