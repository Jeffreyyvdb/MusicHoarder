using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Audio;

/// <summary>A listener's position in a song to decode.</summary>
/// <param name="Frames">How many frames the song has, from <see cref="IPcmDecoder.CountFramesAsync"/>.</param>
/// <param name="StartFrame">The frame the listener starts from.</param>
/// <param name="MaxWait">How long the listener can wait for the decode to start.</param>
public readonly record struct DecodeRequest(string Path, long Frames, long StartFrame, DecodePool Pool, TimeSpan MaxWait);

/// <summary>
/// Decodes audio files to the PCM a <see cref="WavStreamResult"/> carries: 48 kHz, stereo, signed
/// 16-bit little-endian, whatever the source's own rate and layout.
/// </summary>
public interface IPcmDecoder
{
    /// <summary>
    /// How many sample frames the file decodes to at <see cref="WavStreamResult.SampleRate"/>, or null
    /// when its length cannot be read. Read from the container, so for some formats it is a few frames
    /// off what the decoder produces; the stream pads or trims to it.
    /// </summary>
    /// <exception cref="TimeoutException">The server is too busy to say yet; asking again soon will do.</exception>
    Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct);

    /// <summary>
    /// The decoded PCM from the requested frame to the end of the file, or null when the server is
    /// running as many decodes as it allows and none finished in time. Throws when the decoder cannot
    /// be started.
    /// </summary>
    Task<Stream?> OpenAsync(DecodeRequest request, CancellationToken ct);
}

/// <summary>Runs the decodes <see cref="CachedPcmDecoder"/> asks for, one process each.</summary>
public interface IPcmSource
{
    /// <inheritdoc cref="IPcmDecoder.CountFramesAsync"/>
    Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct);

    /// <summary>The decodes <paramref name="pool"/> may run at once.</summary>
    DecodeSlots Slots(DecodePool pool);

    /// <summary>
    /// The decoded PCM from <paramref name="startFrame"/> to the end of the file. Takes over
    /// <paramref name="slot"/>: it is given back when the stream is disposed, which stops the decoder, or
    /// when this throws because the decoder cannot be started.
    /// </summary>
    Stream Start(string path, long startFrame, DecodeSlot slot);
}

/// <summary>Which share of the decode capacity a stream draws on.</summary>
public enum DecodePool
{
    /// <summary>The signed-in owner's and members' streams.</summary>
    Library,

    /// <summary>Anonymous public share-link streams: a small pool of their own, so a flood on a link cannot take the library's.</summary>
    Share,
}

/// <summary>
/// <see cref="IPcmSource"/> over ffmpeg.
///
/// <para>
/// A song may be decoded in several pieces (see <see cref="CachedPcmDecoder"/>), so a piece starting
/// part-way through the file must come out bit-identical to the same samples of a decode from the start, or the joins between
/// ranges would click. ffmpeg's own seek does not guarantee that: an Opus decoder started at a page
/// boundary takes about half a second to converge. So decoding starts <see cref="PrerollFrames"/>
/// early and the lead-in is thrown away, after which the output matches a continuous decode exactly.
/// </para>
/// </summary>
public sealed class FfmpegPcmDecoder(IOptions<MusicEnricherOptions> options, ILogger<FfmpegPcmDecoder> logger) : IPcmSource
{
    /// <summary>One second of lead-in: comfortably past Opus's convergence, and cheap to decode.</summary>
    internal const long PrerollFrames = WavStreamResult.SampleRate;

    /// <summary>
    /// How long a listener waits for ffprobe before being told to come back. Part of
    /// <see cref="WavStreamResult.ReplyWithin"/>.
    /// </summary>
    internal static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(5);

    /// <summary>Longer than any listener waits, so that a file on slow storage has its answer ready for the retry.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Frame counts by file version: a single play asks several times (one per range).</summary>
    private readonly ConcurrentDictionary<AudioFileVersion, long> frameCounts = new();

    // Every probe is a cold open and a few seeks on what may be network storage. As with decodes, share
    // links have a few of their own.
    private readonly SemaphoreSlim probes = new(8, 8);
    private readonly SemaphoreSlim shareProbes = new(2, 2);

    /// <summary>The probes queued or running, each shared by everyone asking. Also the lock for their state.</summary>
    private readonly Dictionary<(AudioFileVersion Version, DecodePool Pool), Probe> probing = [];

    private readonly DecodeSlots decodes = new(options.Value.StreamDecodeConcurrency);
    private readonly DecodeSlots shareDecodes = new(
        Math.Min(options.Value.ShareStreamDecodeConcurrency, options.Value.StreamDecodeConcurrency));

    private sealed class Probe
    {
        public Task<long?> Answer = null!;
        public int Waiting;
        /// <summary>Goes ahead even when nobody is waiting: it is running, or someone was told to come back for it.</summary>
        public bool Wanted;
        public CancellationTokenSource Unwanted { get; } = new();
    }

    public async Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct)
    {
        var version = AudioFileVersion.Of(path);
        if (frameCounts.TryGetValue(version, out var known))
            return known;

        var key = (version, pool);
        Probe? probe;
        lock (probing)
        {
            if (!probing.TryGetValue(key, out probe))
            {
                probing[key] = probe = new Probe();
                var started = probe;
                probe.Answer = Task.Run(() => AnswerAsync(key, started), CancellationToken.None);
            }
            probe.Waiting++;
        }

        var timedOut = false;
        try
        {
            return await probe.Answer.WaitAsync(ProbeWait, ct);
        }
        catch (TimeoutException)
        {
            timedOut = true;
            throw;
        }
        finally
        {
            lock (probing)
            {
                probe.Wanted |= timedOut;
                if (--probe.Waiting == 0 && !probe.Wanted)
                {
                    Forget(key, probe);
                    probe.Unwanted.Cancel();
                }
            }
        }
    }

    private async Task<long?> AnswerAsync((AudioFileVersion Version, DecodePool Pool) key, Probe probe)
    {
        var gate = key.Pool == DecodePool.Share ? shareProbes : probes;
        try
        {
            await gate.WaitAsync(probe.Unwanted.Token);
        }
        catch (OperationCanceledException)
        {
            return null; // to nobody
        }
        try
        {
            lock (probing)
            {
                if (probe.Unwanted.IsCancellationRequested)
                    return null;
                probe.Wanted = true;
            }
            return await RunProbeAsync(key.Version);
        }
        finally
        {
            gate.Release();
            lock (probing)
                Forget(key, probe);
        }
    }

    private void Forget((AudioFileVersion, DecodePool) key, Probe probe)
    {
        if (probing.TryGetValue(key, out var current) && current == probe)
            probing.Remove(key);
    }

    /// <summary>
    /// Asks ffprobe, since ffmpeg does the decoding: for Ogg Opus its duration less the encoder's
    /// pre-skip is exactly what ffmpeg decodes, where TagLib reads it 312 frames short.
    /// </summary>
    private async Task<long?> RunProbeAsync(AudioFileVersion version)
    {
        var path = version.Path;
        var psi = new ProcessStartInfo(FfprobePath(options.Value))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-select_streams", "a:0",
                     "-show_entries", "stream=duration,sample_rate,initial_padding:format=duration",
                     "-of", "json", path,
                 })
            psi.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(psi)!;
            using var timeout = new CancellationTokenSource(ProbeTimeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            string output, errors;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                output = await stdout;
                errors = await stderr;
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                logger.LogWarning("ffprobe took too long reading {Path}", LogSanitizer.ForLog(path));
                return null;
            }
            var frames = FramesFromProbe(output);
            if (frames is null)
                logger.LogWarning("ffprobe could not read the length of {Path}: {Errors}",
                    LogSanitizer.ForLog(path), errors.Trim());
            else
            {
                if (frameCounts.Count > 4096)
                    frameCounts.Clear();
                frameCounts[version] = frames.Value;
            }
            return frames;
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(ex, "ffprobe not found; install ffmpeg or set MusicEnricher:FfmpegPath");
            return null;
        }
    }

    /// <summary>Frames at <see cref="WavStreamResult.SampleRate"/> from ffprobe's JSON, or null.</summary>
    internal static long? FramesFromProbe(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement stream = default;
            if (root.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
                stream = streams[0];
            var seconds = Seconds(stream, "duration")
                ?? (root.TryGetProperty("format", out var format) ? Seconds(format, "duration") : null);
            if (seconds is not > 0)
                return null;
            // Samples the encoder put in front (Opus pre-skip), which the decoder drops.
            var rate = Seconds(stream, "sample_rate");
            if (rate is > 0 && stream.ValueKind == JsonValueKind.Object
                && stream.TryGetProperty("initial_padding", out var padding) && padding.TryGetInt64(out var paddingSamples))
                seconds -= paddingSamples / rate.Value;
            return (long)Math.Round(seconds.Value * WavStreamResult.SampleRate);
        }
        catch (JsonException)
        {
            return null;
        }

        static double? Seconds(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    /// <summary>ffprobe next to the configured ffmpeg, else on PATH.</summary>
    internal static string FfprobePath(MusicEnricherOptions options)
    {
        var ffmpeg = options.FfmpegPath;
        if (string.IsNullOrWhiteSpace(ffmpeg))
            return "ffprobe";
        var directory = Path.GetDirectoryName(ffmpeg);
        var name = Path.GetFileName(ffmpeg).Replace("ffmpeg", "ffprobe", StringComparison.OrdinalIgnoreCase);
        return string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name);
    }

    /// <summary>
    /// Not the whole process tree: neither tool starts children, and looking for them reads the stat file
    /// of every process on the machine, which throws and catches an exception for each one that exits meanwhile.
    /// </summary>
    private static void Kill(Process process)
    {
        try { process.Kill(); }
        catch (InvalidOperationException) { } // exited meanwhile
    }

    public DecodeSlots Slots(DecodePool pool) => pool == DecodePool.Share ? shareDecodes : decodes;

    public Stream Start(string path, long startFrame, DecodeSlot slot)
    {
        var preroll = Math.Min(startFrame, PrerollFrames);
        var ffmpeg = string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath;
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(path, startFrame - preroll))
            psi.ArgumentList.Add(argument);

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            slot.Dispose();
            throw new InvalidOperationException(
                $"ffmpeg not found ('{ffmpeg}'). Put it on PATH or set MusicEnricher:FfmpegPath.", ex);
        }
        catch
        {
            process.Dispose();
            slot.Dispose();
            throw;
        }
        return new DecoderStream(process, preroll * WavStreamResult.BlockAlign, path, logger, slot);
    }

    /// <summary>ffmpeg arguments for decoding <paramref name="path"/> from <paramref name="seekFrame"/>.</summary>
    internal static IReadOnlyList<string> Arguments(string path, long seekFrame)
    {
        var args = new List<string> { "-nostdin", "-v", "error" };
        if (seekFrame > 0)
        {
            // Before -i: an input seek, which ffmpeg makes sample-accurate by decoding and discarding.
            args.Add("-ss");
            args.Add(((decimal)seekFrame / WavStreamResult.SampleRate).ToString("0.######", CultureInfo.InvariantCulture));
        }
        args.AddRange(
        [
            "-i", path,
            // The first audio stream only; embedded cover art is a picture stream.
            "-map", "0:a:0",
            "-ac", "2",
            "-ar", WavStreamResult.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "s16le",
            "-",
        ]);
        return args;
    }

    /// <summary>ffmpeg's stdout, less the pre-roll; disposing it stops ffmpeg.</summary>
    private sealed class DecoderStream(Process process, long prerollBytes, string path, ILogger logger, DecodeSlot slot) : Stream
    {
        private readonly Stream output = process.StandardOutput.BaseStream;
        // Drained all along: a full stderr pipe would stall ffmpeg.
        private readonly Task<string> stderr = process.StandardError.ReadToEndAsync();
        private long toSkip = prerollBytes;
        private bool disposed;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty)
                return 0;
            while (toSkip > 0)
            {
                var skipped = await output.ReadAsync(buffer[..(int)Math.Min(buffer.Length, toSkip)], ct);
                if (skipped == 0)
                    return 0;
                toSkip -= skipped;
            }
            return await output.ReadAsync(buffer, ct);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask DisposeAsync()
        {
            await StopAsync();
            await base.DisposeAsync();
            GC.SuppressFinalize(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                StopAsync().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }

        private async Task StopAsync()
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                // Still running means the range was served or the listener went away: not a failure.
                var stopped = !process.HasExited;
                if (stopped)
                    Kill(process);
                await process.WaitForExitAsync();
                var errors = (await stderr).Trim();
                if (!stopped && process.ExitCode != 0)
                    logger.LogWarning("ffmpeg could not decode {Path} (exit {ExitCode}): {Errors}",
                        LogSanitizer.ForLog(path), process.ExitCode, errors);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Already gone.
            }
            finally
            {
                process.Dispose();
                slot.Dispose();
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
