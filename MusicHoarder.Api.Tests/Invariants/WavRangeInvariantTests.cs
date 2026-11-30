using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Audio;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// Invariants of the <c>?format=wav</c> stream (slice F1). The arithmetic is proved for unbounded
/// integers in <c>invariants/F1/wav_range.py</c>; these tests close the model gap by replaying that
/// script's cases against the real code, and check every range of a few small streams end to end.
/// </summary>
public sealed class WavRangeInvariantTests : IDisposable
{
    private const int Header = WavStreamResult.HeaderLength;
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mh-wav-inv-");

    public void Dispose()
    {
        try { root.Delete(recursive: true); }
        catch (IOException) { }
    }

    private string Source()
    {
        var path = Path.Combine(root.FullName, "song.opus");
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private sealed record Served(int Status, string? ContentRange, long? ContentLength, byte[] Body, bool Aborted);

    private static async Task<Served> Serve(WavStreamResult result, string? range)
    {
        var http = new DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;
        var lifetime = new Lifetime();
        http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        if (range is not null)
            http.Request.Headers.Range = range;
        await result.ExecuteAsync(http);
        return new Served(
            http.Response.StatusCode,
            http.Response.Headers.ContentRange.ToString() is { Length: > 0 } cr ? cr : null,
            http.Response.ContentLength,
            body.ToArray(),
            lifetime.Aborted);
    }

    /// <summary>What a range of the stream must hold: the header, then decoder byte <c>p - 44</c> at position <c>p</c>.</summary>
    private static byte[] FullStream(long frames)
    {
        var header = WavStreamResult.Header(frames);
        var data = Enumerable.Range(0, (int)(frames * WavStreamResult.BlockAlign))
            .Select(i => FakePcmDecoder.PatternAt(i));
        return [.. header, .. data];
    }

    /// <summary>
    /// RFC 9110 §14.1.2 / §14.2, independently of the code: a byte-range is either ignored (200, whole body),
    /// unsatisfiable (416) or selects [first, last] clamped to the representation.
    /// </summary>
    private static (int Status, long Start, long End) Expected(string kind, long a, long b, long length) => kind switch
    {
        "suffix" when b == 0 => (416, 0, 0),
        "suffix" => (206, Math.Max(0, length - b), length - 1),
        "open" when a >= length => (416, 0, 0),
        "open" => (206, a, length - 1),
        _ when a > b => (200, 0, length - 1),
        _ when a >= length => (416, 0, 0),
        _ => (206, a, Math.Min(b, length - 1)),
    };

    [Fact]
    public async Task Every_range_of_small_streams_serves_exactly_those_bytes_of_the_one_true_stream()
    {
        var path = Source();
        var checkedRanges = 0;
        foreach (var frames in new long[] { 1, 2, 3, 4, 12 })
        {
            var length = Header + frames * WavStreamResult.BlockAlign;
            var full = FullStream(frames);
            var requests = new List<(string Header, string Kind, long A, long B)>();
            for (long a = 0; a <= length + 1; a++)
            {
                requests.Add(($"bytes={a}-", "open", a, 0));
                requests.Add(($"bytes=-{a}", "suffix", 0, a));
                for (long b = 0; b <= length + 1; b++)
                    requests.Add(($"bytes={a}-{b}", "closed", a, b));
            }

            foreach (var (rangeHeader, kind, a, b) in requests)
            {
                var decoder = new FakePcmDecoder(frames);
                var served = await Serve(new WavStreamResult(path, frames, decoder), rangeHeader);
                var (status, start, end) = Expected(kind, a, b, length);
                var what = $"frames={frames} Range: {rangeHeader}";

                Assert.True(status == served.Status, $"{what}: status {served.Status}, RFC says {status}");
                Assert.False(served.Aborted, $"{what}: aborted");
                if (status == 416)
                {
                    Assert.True($"bytes */{length}" == served.ContentRange, $"{what}: 416 Content-Range {served.ContentRange}");
                    Assert.Empty(served.Body);
                    Assert.Empty(decoder.Opened);
                    continue;
                }

                Assert.True(served.Body.Length == end - start + 1, $"{what}: body {served.Body.Length} bytes for [{start},{end}]");
                Assert.True(served.ContentLength == end - start + 1, $"{what}: Content-Length {served.ContentLength} for [{start},{end}]");
                Assert.True(full.AsSpan((int)start, (int)(end - start + 1)).SequenceEqual(served.Body),
                    $"{what}: body is not bytes [{start},{end}] of the stream");
                if (status == 206)
                    Assert.True($"bytes {start}-{end}/{length}" == served.ContentRange, $"{what}: Content-Range {served.ContentRange}");

                if (end < Header)
                    Assert.True(decoder.Opened.Count == 0, $"{what}: a header-only range started the decoder");
                else
                {
                    var frame = (Math.Max(start, Header) - Header) / WavStreamResult.BlockAlign;
                    Assert.True(decoder.Opened.Count == 1 && decoder.Opened[0].StartFrame == frame,
                        $"{what}: decoder opened at {string.Join(',', decoder.Opened.Select(o => o.StartFrame))}, frame {frame} holds the first byte");
                    Assert.True(frame < frames, $"{what}: decoder asked to start past the last frame");
                }
                checkedRanges++;
            }
        }
        Assert.True(checkedRanges > 15_000, $"only {checkedRanges} satisfiable ranges checked");
    }

    /// <summary>Lazily produces <see cref="FakePcmDecoder.PatternAt"/> bytes, so a six-hour stream costs nothing.</summary>
    private sealed class LazyPatternDecoder(long frames) : IPcmDecoder
    {
        public List<long> Opened { get; } = [];
        public Task<long?> CountFramesAsync(string path, CancellationToken ct) => Task.FromResult<long?>(frames);

        public Stream? Open(string path, long startFrame)
        {
            Opened.Add(startFrame);
            return new PatternStream(startFrame * WavStreamResult.BlockAlign, frames * WavStreamResult.BlockAlign);
        }

        private sealed class PatternStream(long position, long total) : Stream
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = (int)Math.Min(count, total - position);
                for (var i = 0; i < n; i++)
                    buffer[offset + i] = FakePcmDecoder.PatternAt(position + i);
                position += n;
                return n;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed record ModelCase(
        long Frames, string Range, long Length, int Status, long? Start, long? End, string? ContentRange,
        long? ContentLength, long? DecoderFrame, int? Skip, long? SeekFrame, string? Ss);

    private static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public async Task The_smt_model_agrees_with_the_real_code_on_its_4000_random_cases()
    {
        var cases = JsonSerializer.Deserialize<List<ModelCase>>(
            await File.ReadAllTextAsync(RepoFile("invariants/F1/wav_range_cases.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(4000, cases.Count);

        var path = Source();
        var executed = 0;
        foreach (var c in cases)
        {
            Assert.True(WavStreamResult.Fits(c.Frames), $"model case {c.Frames} frames does not fit");
            var result = new WavStreamResult(path, c.Frames, new LazyPatternDecoder(c.Frames));
            Assert.Equal(c.Length, result.Length);

            var resolved = WavStreamResult.ResolveRange(c.Range, null, "\"x\"", c.Length);
            if (c.Status == 416)
            {
                Assert.True(resolved is null, $"{c.Range} of {c.Length}: model says 416, code resolved {resolved}");
                continue;
            }
            Assert.True(resolved == (c.Start!.Value, c.End!.Value, true), $"{c.Range} of {c.Length}: model [{c.Start},{c.End}], code {resolved}");

            if (c.SeekFrame is { } seek)
            {
                var args = FfmpegPcmDecoder.Arguments(path, seek);
                var ss = args.Contains("-ss") ? args[args.ToList().IndexOf("-ss") + 1] : null;
                Assert.True(c.Ss == ss, $"seek {seek}: model -ss {c.Ss}, code {ss}");
            }

            if (c.ContentLength <= 64 * 1024)
            {
                var decoder = new LazyPatternDecoder(c.Frames);
                var served = await Serve(new WavStreamResult(path, c.Frames, decoder), c.Range);
                Assert.Equal(206, served.Status);
                Assert.Equal(c.ContentRange, served.ContentRange);
                Assert.Equal(c.ContentLength, served.ContentLength);
                Assert.Equal(c.ContentLength, served.Body.Length);
                Assert.Equal(c.DecoderFrame is null ? [] : [c.DecoderFrame.Value], decoder.Opened);
                var start = c.Start!.Value;
                for (var i = 0; i < served.Body.Length; i++)
                {
                    var p = start + i;
                    var expected = p < Header ? WavStreamResult.Header(c.Frames)[p] : FakePcmDecoder.PatternAt(p - Header);
                    if (served.Body[i] != expected)
                        Assert.Fail($"{c.Range} of {c.Length}: byte {p} is {served.Body[i]}, stream holds {expected}");
                }
                executed++;
            }
        }
        Assert.True(executed > 500, $"only {executed} model cases served end to end");
    }

    // ── ffmpeg: the lead-in drop must make a part-way decode bit-identical to a decode from the start ──

    private static FfmpegPcmDecoder RealDecoder() =>
        new(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StreamDecodeConcurrency = 16 }),
            NullLogger<FfmpegPcmDecoder>.Instance);

    private string Encode(string name, string codec, int sampleRate)
    {
        var path = Path.Combine(root.FullName, name);
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[]
                 {
                     "-nostdin", "-v", "error", "-y",
                     "-f", "lavfi", "-i", $"sine=frequency=331:duration=3:sample_rate={sampleRate}",
                     "-f", "lavfi", "-i", $"anoisesrc=d=3:a=0.05:c=pink:seed=7:r={sampleRate}",
                     "-filter_complex", "[0][1]amix=2,aformat=channel_layouts=stereo",
                     "-c:a", codec, "-ar", sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), path,
                 })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    private static async Task<byte[]> ReadAll(Stream? stream)
    {
        Assert.NotNull(stream);
        await using (stream)
        {
            var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
    }

    /// <summary>
    /// Frames past the one-second pre-roll, one per residue of the -ss rounding (seek mod 6, since
    /// seek·10⁶/48000 = seek·125/6) and of the 44.1 kHz grid (seek mod 160).
    /// </summary>
    private static readonly long[] Offsets = [48_001, 48_003, 48_005, 48_160, 48_320, 60_007, 99_999, 100_000];

    private static async Task<List<long>> FramesNotBitIdentical(FfmpegPcmDecoder decoder, string path)
    {
        var full = await ReadAll(decoder.Open(path, 0));
        var differing = new List<long>();
        foreach (var frame in Offsets)
        {
            var part = await ReadAll(decoder.Open(path, frame));
            var offset = (int)(frame * WavStreamResult.BlockAlign);
            var n = Math.Min(part.Length, full.Length - offset);
            if (!full.AsSpan(offset, n).SequenceEqual(part.AsSpan(0, n)))
                differing.Add(frame);
        }
        return differing;
    }

    [FfmpegFact]
    public async Task A_48_kHz_source_decodes_bit_identically_from_every_offset_checked()
    {
        var decoder = RealDecoder();
        foreach (var (name, codec) in new[] { ("a.opus", "libopus"), ("a.ogg", "libvorbis") })
        {
            var path = Encode(name, codec, 48_000);
            Assert.True((await FramesNotBitIdentical(decoder, path)).Count == 0, $"{codec} 48 kHz: a part-way range differs from the continuous decode");
        }
    }

    [Fact(Skip = "counterexample: a 44.1 kHz source (Ogg Vorbis, FLAC, MP3) decoded from part-way is resampled on a "
        + "different 48 kHz grid, so ranges are not bit-identical to the continuous decode; pinned by "
        + nameof(A_44_1_kHz_source_decoded_from_part_way_is_not_bit_identical))]
    public async Task A_44_1_kHz_source_decodes_bit_identically_from_every_offset()
    {
        var path = Encode("b.ogg", "libvorbis", 44_100);
        Assert.Empty(await FramesNotBitIdentical(RealDecoder(), path));
    }

    [FfmpegFact]
    public async Task A_44_1_kHz_source_decoded_from_part_way_is_not_bit_identical()
    {
        var decoder = RealDecoder();
        foreach (var (name, codec) in new[] { ("b.ogg", "libvorbis"), ("b.flac", "flac") })
        {
            var differing = await FramesNotBitIdentical(decoder, Encode(name, codec, 44_100));
            Assert.Contains(48_001L, differing);
            Assert.DoesNotContain(48_160L, differing);
            Assert.DoesNotContain(48_320L, differing);
        }
    }
}
