using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Audio;

public enum TranscodeOutcome
{
    Ok,
    Busy,
    Unavailable,
    Failed,
}

public sealed record TranscodeResult(
    TranscodeOutcome Outcome,
    string? FilePath = null,
    string? ContentType = null,
    string? ETag = null,
    bool FromCache = false);

/// <summary>
/// On-demand, bounded-disk cache of lossy transcoded audio streams (<c>aac</c>, <c>opus</c>,
/// <c>mp3</c>). Cached files are keyed by source path, file length, last-write timestamp, codec, and
/// bitrate so edited or replaced tracks automatically regenerate, while repeat requests and HTTP
/// byte-range seeks serve straight from disk with zero new <c>ffmpeg</c> processes.
/// </summary>
public interface ITranscodeCacheService
{
    string CacheDirectory { get; }

    Task<TranscodeResult> GetOrTranscodeAsync(
        string sourcePath,
        StreamFormat format,
        int bitrate,
        DecodePool pool = DecodePool.Library,
        CancellationToken ct = default);
}

public sealed class TranscodeCacheService(
    string cacheDirectory,
    IOptions<MusicEnricherOptions> options,
    ILogger<TranscodeCacheService> logger) : ITranscodeCacheService, IDisposable
{
    private readonly ConcurrentDictionary<string, Task<TranscodeResult>> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _librarySlots = new(
        Math.Max(1, options.Value.StreamDecodeConcurrency),
        Math.Max(1, options.Value.StreamDecodeConcurrency));
    private readonly SemaphoreSlim _shareSlots = new(
        Math.Max(1, Math.Min(options.Value.ShareStreamDecodeConcurrency, options.Value.StreamDecodeConcurrency)),
        Math.Max(1, Math.Min(options.Value.ShareStreamDecodeConcurrency, options.Value.StreamDecodeConcurrency)));

    private readonly Lock _evictionStateLock = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly HashSet<string> _promotingPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _protectedForCurrentPass = new(StringComparer.Ordinal);
    private readonly HashSet<string> _protectedForNextPass = new(StringComparer.Ordinal);
    private bool _evictionRunning;
    private bool _evictionPending;
    private long _knownBytes = -1;
    private long _addedSinceScanStart;
    private TaskCompletionSource? _evictionIdleTcs;
    private bool _disposed;

    public string CacheDirectory => cacheDirectory;

    /// <summary>
    /// How long a request waits for its transcode. A long track takes longer than the frontend proxy
    /// waits for a response, and "come back" is an answer a client can act on.
    /// </summary>
    internal TimeSpan MaxWait { get; init; } = WavStreamResult.ReplyWithin;

    /// <summary>
    /// Minimum interval between LRU timestamp writes for the same cached file so rapid HTTP
    /// byte-range seeks do not issue redundant filesystem metadata writes.
    /// </summary>
    internal TimeSpan LruTouchCooldown { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Optional synchronization hook invoked at the start of each background eviction pass.</summary>
    internal Func<CancellationToken, Task>? OnBeforeEvictionScanAsync { get; init; }

    internal Task WaitForEvictionAsync(CancellationToken ct = default)
    {
        lock (_evictionStateLock)
        {
            if (!_evictionRunning)
                return Task.CompletedTask;

            _evictionIdleTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _evictionIdleTcs.Task.WaitAsync(ct);
        }
    }

    public void Dispose()
    {
        lock (_evictionStateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _evictionIdleTcs?.TrySetCanceled();
            _evictionIdleTcs = null;
        }

        try { _shutdownCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<TranscodeResult> GetOrTranscodeAsync(
        string sourcePath,
        StreamFormat format,
        int bitrate,
        DecodePool pool = DecodePool.Library,
        CancellationToken ct = default)
    {
        if (!StreamFormats.IsTranscoded(format))
            throw new ArgumentException($"Unsupported transcode format: {format}", nameof(format));

        ct.ThrowIfCancellationRequested();

        var (key, hash, cacheFile, exists) = await Task.Run(() =>
        {
            var info = new FileInfo(sourcePath);
            var k = CacheKey(sourcePath, info.Length, info.LastWriteTimeUtc.Ticks, format, bitrate);
            var h = Hash(k);
            var file = CacheFileForHash(cacheDirectory, h, format);
            var hit = TryTouchCacheHit(file);
            return (k, h, file, hit);
        }, ct).ConfigureAwait(false);

        var contentType = StreamFormats.ContentTypeFor(format);
        var etag = ETagForHash(hash);

        if (exists)
            return new TranscodeResult(TranscodeOutcome.Ok, cacheFile, contentType, etag, FromCache: true);

        try
        {
            return await TranscodeOnceAsync(key, hash, sourcePath, format, bitrate, cacheFile, contentType, etag, pool)
                .WaitAsync(MaxWait, ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The transcode goes on: whoever asks again finds the finished file.
            return new TranscodeResult(TranscodeOutcome.Busy);
        }
    }

    private Task<TranscodeResult> TranscodeOnceAsync(
        string key,
        string hash,
        string sourcePath,
        StreamFormat format,
        int bitrate,
        string cacheFile,
        string contentType,
        string etag,
        DecodePool pool)
    {
        while (true)
        {
            if (_inFlight.TryGetValue(key, out var running))
                return running;

            var done = new TaskCompletionSource<TranscodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_inFlight.TryAdd(key, done.Task))
                continue;

            _ = Task.Run(RunAsync);
            return done.Task;

            async Task RunAsync()
            {
                try
                {
                    var result = await TranscodeToFileAsync(
                        sourcePath, format, bitrate, cacheFile, contentType, etag, pool).ConfigureAwait(false);
                    done.SetResult(result);
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
                finally
                {
                    _inFlight.TryRemove(new KeyValuePair<string, Task<TranscodeResult>>(key, done.Task));
                }
            }
        }
    }

    private async Task<TranscodeResult> TranscodeToFileAsync(
        string sourcePath,
        StreamFormat format,
        int bitrate,
        string cacheFile,
        string contentType,
        string etag,
        DecodePool pool)
    {
        // Re-check after winning single-flight in case another pass finished right before us.
        if (TryTouchCacheHit(cacheFile))
            return new TranscodeResult(TranscodeOutcome.Ok, cacheFile, contentType, etag, FromCache: true);

        var slots = pool == DecodePool.Share ? _shareSlots : _librarySlots;
        if (!slots.Wait(0))
            return new TranscodeResult(TranscodeOutcome.Busy);

        string? tmpPath = null;
        bool slotReleased = false;
        bool promotingRegistered = false;
        try
        {
            var dir = Path.GetDirectoryName(cacheFile)!;
            Directory.CreateDirectory(dir);
            var ext = StreamFormats.FileExtensionFor(format);
            tmpPath = $"{cacheFile}.{Guid.NewGuid():N}.tmp{ext}";

            var ffmpeg = string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath;
            var psi = new ProcessStartInfo(ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in Arguments(sourcePath, format, bitrate, tmpPath))
                psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                logger.LogWarning(ex, "ffmpeg not found ('{Ffmpeg}'); install ffmpeg or set MusicEnricher:FfmpegPath", ffmpeg);
                return new TranscodeResult(TranscodeOutcome.Unavailable);
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(_shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); }
                catch { }
                return new TranscodeResult(TranscodeOutcome.Failed);
            }
            _ = await stdoutTask.ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            if (process.ExitCode != 0)
            {
                logger.LogWarning(
                    "ffmpeg transcode failed for {Path} ({Format}@{Bitrate}k, exit {ExitCode}): {Errors}",
                    LogSanitizer.ForLog(sourcePath), format, bitrate, process.ExitCode, stderr);
                return new TranscodeResult(TranscodeOutcome.Failed);
            }

            var tmpInfo = new FileInfo(tmpPath);
            if (!tmpInfo.Exists || tmpInfo.Length == 0)
            {
                logger.LogWarning(
                    "ffmpeg produced an empty output file for {Path} ({Format}@{Bitrate}k)",
                    LogSanitizer.ForLog(sourcePath), format, bitrate);
                return new TranscodeResult(TranscodeOutcome.Failed);
            }

            var promotedBytes = tmpInfo.Length;
            lock (_evictionStateLock)
                _promotingPaths.Add(cacheFile);
            promotingRegistered = true;

            File.Move(tmpPath, cacheFile, overwrite: true);
            tmpPath = null; // Promoted; do not delete in finally.
            TouchLruTimestamp(cacheFile);

            slots.Release();
            slotReleased = true;

            ScheduleEvictionIfNeeded(cacheFile, promotedBytes);
            promotingRegistered = false;

            return new TranscodeResult(TranscodeOutcome.Ok, cacheFile, contentType, etag, FromCache: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Transcode cache I/O failure for {Path} ({Format}@{Bitrate}k)",
                LogSanitizer.ForLog(sourcePath), format, bitrate);
            return new TranscodeResult(TranscodeOutcome.Failed);
        }
        finally
        {
            if (promotingRegistered)
            {
                lock (_evictionStateLock)
                    _promotingPaths.Remove(cacheFile);
            }
            if (!slotReleased)
                slots.Release();
            if (tmpPath is not null)
                TryDeleteFile(tmpPath);
        }
    }

    private void ScheduleEvictionIfNeeded(string cacheFile, long addedBytes)
    {
        var maxBytes = options.Value.TranscodeCacheMaxBytes;
        bool startWorker = false;

        lock (_evictionStateLock)
        {
            _promotingPaths.Remove(cacheFile);
            if (_disposed || maxBytes <= 0)
                return;

            _addedSinceScanStart += addedBytes;
            var needsEviction = _knownBytes < 0 || (_knownBytes + _addedSinceScanStart > maxBytes);

            if (_evictionRunning)
            {
                _protectedForCurrentPass.Add(cacheFile);
                _protectedForNextPass.Add(cacheFile);
                if (needsEviction)
                    _evictionPending = true;
            }
            else if (needsEviction)
            {
                _protectedForNextPass.Add(cacheFile);
                _evictionRunning = true;
                _evictionPending = false;
                startWorker = true;
            }
        }

        if (startWorker)
            _ = Task.Run(RunBackgroundEvictionLoopAsync);
    }

    private async Task RunBackgroundEvictionLoopAsync()
    {
        var ct = _shutdownCts.Token;
        try
        {
            while (true)
            {
                lock (_evictionStateLock)
                {
                    if (_disposed)
                        return;

                    _protectedForCurrentPass.Clear();
                    foreach (var p in _protectedForNextPass)
                        _protectedForCurrentPass.Add(p);
                    _protectedForNextPass.Clear();

                    _addedSinceScanStart = 0;
                    _evictionPending = false;
                }

                var scannedBytes = await RunEvictionPassAsync(ct).ConfigureAwait(false);

                lock (_evictionStateLock)
                {
                    _protectedForCurrentPass.Clear();

                    if (scannedBytes >= 0)
                        _knownBytes = scannedBytes;

                    var maxBytes = options.Value.TranscodeCacheMaxBytes;
                    var needsFollowUp = !_disposed
                        && scannedBytes >= 0
                        && maxBytes > 0
                        && (_evictionPending
                            || (_addedSinceScanStart > 0 && _knownBytes + _addedSinceScanStart > maxBytes));

                    if (!needsFollowUp)
                    {
                        _protectedForNextPass.Clear();
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host shutdown or disposal; exit cleanly.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Background transcode cache eviction failed");
        }
        finally
        {
            lock (_evictionStateLock)
            {
                _protectedForCurrentPass.Clear();
                _protectedForNextPass.Clear();
                _evictionRunning = false;
                _evictionPending = false;
                _evictionIdleTcs?.TrySetResult();
                _evictionIdleTcs = null;
            }
        }
    }

    private async Task<long> RunEvictionPassAsync(CancellationToken ct)
    {
        if (OnBeforeEvictionScanAsync is { } beforeScan)
            await beforeScan(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        var maxBytes = options.Value.TranscodeCacheMaxBytes;
        if (maxBytes <= 0 || !Directory.Exists(cacheDirectory))
            return 0;

        var entries = new List<(string Path, long Length, DateTime LastWriteUtc)>();
        long totalBytes = 0;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.AllDirectories);
        }
        catch (DirectoryNotFoundException)
        {
            return 0;
        }

        foreach (var file in files)
        {
            if (ct.IsCancellationRequested)
                return -1;

            if (file.Contains(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists)
                    continue;
                totalBytes += info.Length;
                entries.Add((file, info.Length, info.LastWriteTimeUtc));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (totalBytes <= maxBytes)
            return totalBytes;

        entries.Sort(static (a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));

        foreach (var entry in entries)
        {
            if (ct.IsCancellationRequested)
                return -1;

            if (totalBytes <= maxBytes)
                break;
            if (IsProtected(entry.Path))
                continue;
            if (TryDeleteFile(entry.Path))
                totalBytes -= entry.Length;
        }

        return totalBytes;
    }

    private bool IsProtected(string path)
    {
        lock (_evictionStateLock)
        {
            return _promotingPaths.Contains(path)
                || _protectedForCurrentPass.Contains(path)
                || _protectedForNextPass.Contains(path);
        }
    }

    private bool TryTouchCacheHit(string path)
    {
        var cacheInfo = new FileInfo(path);
        if (!cacheInfo.Exists)
            return false;

        if (DateTime.UtcNow - cacheInfo.LastWriteTimeUtc >= LruTouchCooldown)
            TouchLruTimestamp(path);

        return true;
    }

    /// <summary>ffmpeg arguments to transcode <paramref name="sourcePath"/> into <paramref name="outputPath"/>.</summary>
    internal static IReadOnlyList<string> Arguments(string sourcePath, StreamFormat format, int bitrate, string outputPath)
    {
        var args = new List<string>
        {
            "-nostdin",
            "-v", "error",
            "-y",
            "-i", sourcePath,
            "-map", "0:a:0",
            "-vn",
        };

        switch (format)
        {
            case StreamFormat.Aac:
                args.AddRange(["-c:a", "aac", "-b:a", $"{bitrate}k", "-movflags", "+faststart", "-f", "mp4", outputPath]);
                break;
            case StreamFormat.Opus:
                // bitexact: without it every run draws a new Ogg stream serial, so the same song transcoded again
                // after a restart is another file under the same ETag, and a resumed download joins the two.
                args.AddRange(["-c:a", "libopus", "-b:a", $"{bitrate}k", "-vbr", "on", "-fflags", "+bitexact", "-f", "ogg", outputPath]);
                break;
            case StreamFormat.Mp3:
                args.AddRange(["-c:a", "libmp3lame", "-b:a", $"{bitrate}k", "-f", "mp3", outputPath]);
                break;
            default:
                throw new ArgumentException($"Unsupported transcode format: {format}", nameof(format));
        }

        return args;
    }

    internal static string CacheKey(string sourcePath, long length, long lastWriteTicks, StreamFormat format, int bitrate) =>
        string.Join('|', sourcePath, length, lastWriteTicks, format.ToString().ToLowerInvariant(), bitrate);

    internal static string CacheFileForHash(string rootDir, string hash, StreamFormat format) =>
        Path.Combine(rootDir, hash[..2], $"{hash}{StreamFormats.FileExtensionFor(format)}");

    internal static string ETagForHash(string hash) => $"\"{hash[..16]}\"";

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void TouchLruTimestamp(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch { }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Returns a ProblemDetails response with a <c>Retry-After</c> header (used when the transcode
/// concurrency pool is saturated).
/// </summary>
internal sealed class RetryAfterProblemResult(string detail, int statusCode, int retryAfterSeconds) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Results.Problem(detail: detail, statusCode: statusCode).ExecuteAsync(httpContext);
    }
}
