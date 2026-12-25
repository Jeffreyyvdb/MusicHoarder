using System.Diagnostics;
using System.Globalization;

namespace MusicHoarder.Api.Audio;

/// <summary>Outcome of opening a live CBR MP3 transcode stream.</summary>
public enum LiveMp3Outcome
{
    Ok,
    Cached,
    Busy,
    Unavailable,
    Failed,
}

/// <summary>
/// A live or cached CBR MP3 stream opened by <see cref="ILiveMp3Transcoder"/>.
/// Either wraps a finished cached file (<see cref="CachedFilePath"/>) or a growing transcode stream
/// (<see cref="Stream"/>) that the caller disposes when the response finishes.
/// </summary>
public sealed record LiveMp3OpenResult(
    LiveMp3Outcome Outcome,
    Stream? Stream = null,
    string? CachedFilePath = null,
    string? ETag = null);

/// <summary>
/// Streams CBR MP3 (<c>?format=mp3&amp;bitrate=...</c>) while ffmpeg encodes it, promoting finished
/// outputs into the persistent transcode cache.
/// </summary>
public interface ILiveMp3Transcoder
{
    /// <summary>Returns the cached file and ETag when this CBR MP3 is already on disk, else null.</summary>
    TranscodeResult? TryGetCachedMp3(string sourcePath, int bitrate);

    /// <summary>Deterministic ETag for the CBR MP3 of <paramref name="sourcePath"/> at <paramref name="bitrate"/>.</summary>
    string GetMp3ETag(string sourcePath, int bitrate);

    /// <summary>
    /// Opens a stream positioned at <paramref name="rangeStart"/> for a song whose CBR MP3 length is
    /// <paramref name="declaredLength"/> bytes. Returns immediately once ffmpeg has started (or a
    /// running encode is joined), without waiting for the whole song to finish encoding.
    /// </summary>
    Task<LiveMp3OpenResult> OpenLiveMp3Async(
        string sourcePath,
        int bitrate,
        long declaredLength,
        long rangeStart,
        DecodePool pool,
        TimeSpan maxWait,
        CancellationToken ct);
}

/// <summary>
/// Streams a song transcoded to 48 kHz stereo CBR MP3 while ffmpeg encodes it, answering byte-range
/// requests from the first frame instead of waiting for the whole file to finish encoding.
///
/// <para>
/// At 48 kHz with bit reservoir disabled (<c>-reservoir 0</c>), Xing header omitted
/// (<c>-write_xing 0</c>), and no ID3 tags (<c>-id3v2_version 0</c>), every MPEG-1 Layer III frame
/// encodes 1,152 samples into exactly <c>bitrate × 3</c> bytes (384 / 576 / 768 / 960 bytes for
/// 128 / 192 / 256 / 320 kbps, with zero padding bits). The total byte length is therefore known
/// from <see cref="IPcmDecoder.CountFramesAsync"/> before the first byte is encoded, so every
/// browser and mobile player (including iOS AVPlayer and Safari) gets exact <c>Content-Length</c>
/// and byte-range seeking while audio starts in ~150 ms instead of 3–8+ s.
/// </para>
/// </summary>
internal sealed class Mp3StreamResult(
    string sourcePath,
    long sampleFrames,
    int bitrate,
    ILiveMp3Transcoder transcoder,
    DecodePool pool = DecodePool.Library) : IResult
{
    public const int SampleRate = WavStreamResult.SampleRate;
    public const int Channels = 2;
    public const int SamplesPerFrame = 1152;

    /// <summary>LAME encoder delay (576 + 529 samples) added at the start of a 48 kHz stereo stream.</summary>
    public const int EncoderDelaySamples = 1105;

    /// <summary>
    /// Maximum shortfall (~1 s) between declared and encoded length that is padded with silent CBR
    /// MP3 frames; a larger gap means ffmpeg failed mid-stream and the response is aborted.
    /// </summary>
    internal const int MaxPaddingFrames = 42;

    /// <summary>How far ahead of the running encode a seek waits before starting a seek-ahead encode.</summary>
    internal const int SeekAheadSeconds = 30;

    /// <summary>Lead-in MP3 frames decoded and discarded on a seek-ahead encode so MDCT overlap settles cleanly.</summary>
    internal const int SeekPrerollFrames = 10;

    public TimeSpan MaxWait { get; init; } = WavStreamResult.ReplyWithin;

    /// <summary>Exact encoded byte size of one 48 kHz CBR MP3 frame at <paramref name="bitrate"/> kbps.</summary>
    public static int FrameBytes(int bitrate) => bitrate * 3;

    /// <summary>Number of CBR MP3 frames produced for <paramref name="sampleFrames"/> 48 kHz PCM frames.</summary>
    public static long FrameCount(long sampleFrames) =>
        (sampleFrames + EncoderDelaySamples + SamplesPerFrame - 1) / SamplesPerFrame;

    /// <summary>Exact total byte length of the CBR MP3 stream.</summary>
    public static long ByteLength(long sampleFrames, int bitrate) =>
        FrameCount(sampleFrames) * FrameBytes(bitrate);

    /// <summary>Bytes of audio corresponding to <see cref="SeekAheadSeconds"/> at <paramref name="bitrate"/> kbps.</summary>
    public static long SeekAheadBytes(int bitrate) => (long)SeekAheadSeconds * bitrate * 125;

    public long Length => ByteLength(sampleFrames, bitrate);

    /// <summary>
    /// Builds one standards-compliant silent MPEG-1 Layer III 48 kHz stereo CBR frame at
    /// <paramref name="bitrate"/> kbps (all-zero side info and main_data = pure digital silence).
    /// </summary>
    internal static byte[] SilentFrame(int bitrate)
    {
        byte b2 = bitrate switch
        {
            128 => 0x94,
            192 => 0xB4,
            256 => 0xD4,
            320 => 0xE4,
            _ => throw new ArgumentOutOfRangeException(nameof(bitrate), bitrate, "Unsupported CBR MP3 bitrate."),
        };
        var frame = new byte[FrameBytes(bitrate)];
        frame[0] = 0xFF;
        frame[1] = 0xFB; // MPEG-1, Layer III, no CRC
        frame[2] = b2;   // bitrate index + 48 kHz (01) + padding 0 + private 0
        frame[3] = 0x00; // Stereo
        return frame;
    }

    /// <summary>
    /// ffmpeg arguments to encode <paramref name="sourcePath"/> to deterministic 48 kHz CBR MP3.
    /// When <paramref name="seekSeconds"/> is positive, input-seeks before <c>-i</c>.
    /// </summary>
    internal static IReadOnlyList<string> Arguments(
        string sourcePath,
        int bitrate,
        string outputTarget,
        double seekSeconds = 0,
        bool flushPackets = false)
    {
        var args = new List<string>
        {
            "-nostdin",
            "-v", "error",
        };
        if (outputTarget != "pipe:1")
            args.Add("-y");
        if (seekSeconds > 0)
        {
            args.Add("-ss");
            args.Add(seekSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        }
        args.AddRange(
        [
            "-i", sourcePath,
            "-map", "0:a:0",
            "-vn",
            "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
            "-ac", Channels.ToString(CultureInfo.InvariantCulture),
            "-c:a", "libmp3lame",
            "-b:a", $"{bitrate}k",
            "-reservoir", "0",
            "-write_xing", "0",
            "-id3v2_version", "0",
            "-f", "mp3",
        ]);
        if (flushPackets)
            args.AddRange(["-flush_packets", "1"]);
        args.Add(outputTarget);
        return args;
    }

    public async Task ExecuteAsync(HttpContext http)
    {
        var response = http.Response;
        var ct = http.RequestAborted;
        var length = Length;
        var etag = transcoder.GetMp3ETag(sourcePath, bitrate);
        var headers = http.Request.Headers;
        var range = WavStreamResult.ResolveRange(headers.Range, headers.IfRange, etag, length);

        if (range is null)
        {
            response.ContentType = StreamFormats.ContentTypeFor(StreamFormat.Mp3);
            response.Headers.AcceptRanges = "bytes";
            response.Headers.ETag = etag;
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            response.Headers.ContentRange = $"bytes */{length}";
            return;
        }

        var (start, end, partial) = range.Value;
        var count = end - start + 1;

        if (HttpMethods.IsHead(http.Request.Method))
        {
            response.ContentType = StreamFormats.ContentTypeFor(StreamFormat.Mp3);
            response.Headers.AcceptRanges = "bytes";
            response.Headers.ETag = etag;
            response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            if (partial)
                response.Headers.ContentRange = $"bytes {start}-{end}/{length}";
            response.ContentLength = count;
            return;
        }

        var wait = MaxWait > TimeSpan.Zero ? MaxWait : TimeSpan.FromMilliseconds(1);
        LiveMp3OpenResult opened;
        try
        {
            opened = await transcoder.OpenLiveMp3Async(sourcePath, bitrate, length, start, pool, wait, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        switch (opened.Outcome)
        {
            case LiveMp3Outcome.Busy:
                await new RetryAfterProblemResult(
                    "The server is busy transcoding other streams. Try again shortly.",
                    StatusCodes.Status503ServiceUnavailable,
                    retryAfterSeconds: 2).ExecuteAsync(http);
                return;
            case LiveMp3Outcome.Unavailable:
                await Results.Problem(
                    detail: "Audio transcoding is unavailable because ffmpeg is not installed.",
                    statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(http);
                return;
            case LiveMp3Outcome.Failed:
                await Results.Problem(
                    detail: "The server could not transcode this track for playback.",
                    statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(http);
                return;
            case LiveMp3Outcome.Cached when opened.CachedFilePath is not null:
                {
                    FileStream? cached = null;
                    try
                    {
                        cached = new FileStream(
                            opened.CachedFilePath, FileMode.Open, FileAccess.Read,
                            FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    }
                    catch (IOException)
                    {
                        await Results.Problem(
                            detail: "The transcoded track could not be opened for streaming.",
                            statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(http);
                        return;
                    }
                    var entityTag = opened.ETag is not null
                        ? Microsoft.Net.Http.Headers.EntityTagHeaderValue.Parse(opened.ETag)
                        : null;
                    await Results.Stream(
                        cached,
                        contentType: StreamFormats.ContentTypeFor(StreamFormat.Mp3),
                        entityTag: entityTag,
                        enableRangeProcessing: true).ExecuteAsync(http);
                    return;
                }
        }

        await using var stream = opened.Stream!;
        response.ContentType = StreamFormats.ContentTypeFor(StreamFormat.Mp3);
        response.Headers.AcceptRanges = "bytes";
        response.Headers.ETag = opened.ETag ?? etag;
        response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        if (partial)
            response.Headers.ContentRange = $"bytes {start}-{end}/{length}";
        response.ContentLength = count;
        await response.StartAsync(ct);

        try
        {
            var buffer = new byte[64 * 1024];
            var remaining = count;
            var firstChunk = true;
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
                if (read == 0)
                    break;
                await response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                if (firstChunk)
                {
                    await response.Body.FlushAsync(ct);
                    firstChunk = false;
                }
                remaining -= read;
            }

            if (remaining > 0)
                http.Abort();
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            // The listener skipped or seeked; the live encode continues briefly for follow-up ranges.
        }
    }
}
