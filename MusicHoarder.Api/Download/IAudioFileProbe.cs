using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Download;

/// <summary>What a cheap header read of an audio file can tell us. Null duration = not readable.</summary>
public readonly record struct AudioProbeResult(int DurationMs);

/// <summary>
/// Reads an audio file's header far enough to prove it is a parseable track with a known duration.
/// Abstracted so the staged-source release can be exercised over a mock filesystem in tests; the
/// production implementation is TagLib, the same reader the scanner already trusts, with ffprobe
/// as a second opinion (<see cref="FallbackAudioFileProbe"/>).
/// </summary>
public interface IAudioFileProbe
{
    /// <summary>Returns null when the file cannot be opened or parsed as audio.</summary>
    AudioProbeResult? Probe(string path);
}

public sealed class TagLibAudioFileProbe(ILogger<TagLibAudioFileProbe> logger) : IAudioFileProbe
{
    public AudioProbeResult? Probe(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            var duration = file.Properties?.Duration.TotalMilliseconds ?? 0;
            if (duration > 0)
                return new AudioProbeResult((int)duration);
            logger.LogWarning("TagLib read no duration from {Path} ({MimeType})",
                LogSanitizer.ForLog(path), file.MimeType);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TagLib could not read {Path}", LogSanitizer.ForLog(path));
            return null;
        }
    }
}

/// <summary>
/// Asks <paramref name="fallback"/> when <paramref name="primary"/> cannot read a file. TagLib fails
/// on some Ogg Opus files that ffprobe (and the player) read fine, and a release check that calls a
/// good library copy unreadable keeps its download source staged forever.
/// </summary>
public sealed class FallbackAudioFileProbe(
    IAudioFileProbe primary,
    IAudioFileProbe fallback,
    ILogger<FallbackAudioFileProbe> logger) : IAudioFileProbe
{
    public AudioProbeResult? Probe(string path)
    {
        if (primary.Probe(path) is { DurationMs: > 0 } read)
            return read;

        if (fallback.Probe(path) is not { DurationMs: > 0 } second)
            return null;
        logger.LogWarning("Audio probe: TagLib could not read {Path}, ffprobe reads it as {DurationMs} ms of audio",
            LogSanitizer.ForLog(path), second.DurationMs);
        return second;
    }
}

/// <summary>
/// Reads the first audio stream's duration with ffprobe (next to the configured ffmpeg, else on PATH).
/// </summary>
public sealed class FfprobeAudioFileProbe(IOptions<MusicEnricherOptions> options, ILogger<FfprobeAudioFileProbe> logger)
    : IAudioFileProbe
{
    /// <summary>Longer than any track; a larger reading is a broken header, not a song.</summary>
    internal static readonly TimeSpan MaxPlausibleDuration = TimeSpan.FromHours(24);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public AudioProbeResult? Probe(string path)
    {
        var psi = new ProcessStartInfo(FfmpegPcmDecoder.FfprobePath(options.Value))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-select_streams", "a:0",
                     "-show_entries", "stream=codec_type,duration:format=duration",
                     "-of", "json", path,
                 })
            psi.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Timeout))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { } // exited meanwhile
                logger.LogWarning("ffprobe took too long reading {Path}", LogSanitizer.ForLog(path));
                return null;
            }
            var result = ResultFromProbe(stdout.GetAwaiter().GetResult());
            if (result is null)
                logger.LogWarning("ffprobe could not read {Path} as audio: {Errors}",
                    LogSanitizer.ForLog(path), stderr.GetAwaiter().GetResult().Trim());
            return result;
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(ex, "ffprobe not found; install ffmpeg or set MusicEnricher:FfmpegPath");
            return null;
        }
    }

    /// <summary>
    /// The duration of the first audio stream in ffprobe's JSON (the container's when the stream has
    /// none), or null when there is no audio stream or the duration is not plausible.
    /// </summary>
    internal static AudioProbeResult? ResultFromProbe(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("streams", out var streams)
                || streams.ValueKind != JsonValueKind.Array
                || streams.GetArrayLength() == 0)
                return null;
            var stream = streams[0];
            if (!stream.TryGetProperty("codec_type", out var type) || type.GetString() != "audio")
                return null;
            var seconds = Seconds(stream)
                ?? (root.TryGetProperty("format", out var format) ? Seconds(format) : null);
            if (seconds is not > 0 || seconds.Value > MaxPlausibleDuration.TotalSeconds)
                return null;
            return new AudioProbeResult((int)Math.Round(seconds.Value * 1000));
        }
        catch (JsonException)
        {
            return null;
        }

        static double? Seconds(JsonElement element) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("duration", out var value)
            && value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }
}
