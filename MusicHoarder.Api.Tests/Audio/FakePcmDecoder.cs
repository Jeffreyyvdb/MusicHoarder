using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Audio;

/// <summary>
/// Stands in for ffmpeg. The file "decodes" to <paramref name="producedFrames"/> frames (by default the
/// length it reports) of a byte pattern that encodes each byte's own offset in the data, so a test can
/// tell exactly which bytes a range was served from.
/// </summary>
internal sealed class FakePcmDecoder(long? frames = 1_000, long? producedFrames = null, bool busy = false) : IPcmDecoder
{
    public List<(string Path, long StartFrame)> Opened { get; } = [];

    public Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct) => Task.FromResult(frames);

    public Task<Stream?> OpenAsync(DecodeRequest request, CancellationToken ct) =>
        Task.FromResult(busy ? null : Open(request.Path, request.StartFrame));

    private Stream? Open(string path, long startFrame)
    {
        Opened.Add((path, startFrame));
        var total = (producedFrames ?? frames ?? 0) * WavStreamResult.BlockAlign;
        var start = startFrame * WavStreamResult.BlockAlign;
        var bytes = new byte[Math.Max(0, total - start)];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = PatternAt(start + i);
        return new MemoryStream(bytes);
    }

    /// <summary>The byte the fake decoder produces at <paramref name="dataOffset"/> into the PCM.</summary>
    public static byte PatternAt(long dataOffset) => (byte)(dataOffset % 251);
}

internal sealed class AbortRecorder : IHttpRequestLifetimeFeature
{
    public CancellationToken RequestAborted { get; set; }
    public bool Aborted { get; private set; }
    public void Abort() => Aborted = true;
}

internal static class WavTestAudio
{
    internal static FfmpegPcmDecoder RealDecoder(int concurrency = 16) =>
        new(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StreamDecodeConcurrency = concurrency }),
            NullLogger<FfmpegPcmDecoder>.Instance);

    internal static async Task<byte[]> ReadAll(Stream? stream)
    {
        Assert.NotNull(stream);
        await using (stream)
        {
            var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
    }
}

internal static class FfmpegPcmDecoderExtensions
{
    /// <summary>A decode straight from ffmpeg, or null when every slot is taken.</summary>
    public static Stream? Open(this FfmpegPcmDecoder decoder, string path, long startFrame, DecodePool pool = DecodePool.Library) =>
        decoder.Slots(pool).TakeAsync(TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult() is { } slot
            ? decoder.Start(path, startFrame, slot)
            : null;
}
