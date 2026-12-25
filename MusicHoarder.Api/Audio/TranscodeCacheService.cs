using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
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
    ILogger<TranscodeCacheService> logger) : ITranscodeCacheService, ILiveMp3Transcoder, IDisposable
{
    private readonly ConcurrentDictionary<string, Task<TranscodeResult>> _inFlight = new(StringComparer.Ordinal);
    private readonly Lock _liveLock = new();
    private readonly Dictionary<string, LiveMp3Session> _liveMp3 = new(StringComparer.Ordinal);
    private TaskCompletionSource _liveSessionAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _liveUseCounter;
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

    /// <summary>
    /// How long a live CBR MP3 encode continues after its last reader disconnects so follow-up byte-range
    /// requests can rejoin it and short tracks finish into the cache without leaking slots on long skips.
    /// </summary>
    internal TimeSpan LiveAbandonAfter { get; init; } = TimeSpan.FromSeconds(5);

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
        List<LiveMp3Session> activeLive;
        lock (_evictionStateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _evictionIdleTcs?.TrySetCanceled();
            _evictionIdleTcs = null;
        }

        lock (_liveLock)
        {
            activeLive = [.. _liveMp3.Values];
            _liveMp3.Clear();
        }

        foreach (var session in activeLive)
        {
            try { session.Stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        try { _shutdownCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public TranscodeResult? TryGetCachedMp3(string sourcePath, int bitrate)
    {
        var info = new FileInfo(sourcePath);
        if (!info.Exists)
            return null;
        var key = CacheKey(sourcePath, info.Length, info.LastWriteTimeUtc.Ticks, StreamFormat.Mp3, bitrate);
        var hash = Hash(key);
        var file = CacheFileForHash(cacheDirectory, hash, StreamFormat.Mp3);
        if (!TryTouchCacheHit(file))
            return null;
        return new TranscodeResult(
            TranscodeOutcome.Ok,
            file,
            StreamFormats.ContentTypeFor(StreamFormat.Mp3),
            ETagForHash(hash),
            FromCache: true);
    }

    public string GetMp3ETag(string sourcePath, int bitrate)
    {
        var info = new FileInfo(sourcePath);
        var key = CacheKey(sourcePath, info.Exists ? info.Length : 0, info.Exists ? info.LastWriteTimeUtc.Ticks : 0, StreamFormat.Mp3, bitrate);
        return ETagForHash(Hash(key));
    }

    public async Task<LiveMp3OpenResult> OpenLiveMp3Async(
        string sourcePath,
        int bitrate,
        long declaredLength,
        long rangeStart,
        DecodePool pool,
        TimeSpan maxWait,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var (key, hash, cacheFile, sourceLength, sourceLastWriteTicks, exists) = await Task.Run(() =>
        {
            var info = new FileInfo(sourcePath);
            var len = info.Exists ? info.Length : 0;
            var ticks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
            var k = CacheKey(sourcePath, len, ticks, StreamFormat.Mp3, bitrate);
            var h = Hash(k);
            var file = CacheFileForHash(cacheDirectory, h, StreamFormat.Mp3);
            var hit = TryTouchCacheHit(file);
            return (k, h, file, len, ticks, hit);
        }, ct).ConfigureAwait(false);

        var etag = ETagForHash(hash);
        if (exists)
            return new LiveMp3OpenResult(LiveMp3Outcome.Cached, CachedFilePath: cacheFile, ETag: etag);

        var slots = pool == DecodePool.Share ? _shareSlots : _librarySlots;
        if (TryJoinLiveMp3(key, sourcePath, bitrate, rangeStart, etag, slots) is { } joined)
            return joined;

        // Wait for a decode slot, waking early if another request starts the same key while we wait.
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var slotTask = slots.WaitAsync(maxWait, leaving.Token);
        bool slotAcquired = false;
        try
        {
            while (!slotTask.IsCompleted)
            {
                Task added;
                lock (_liveLock)
                    added = _liveSessionAdded.Task;
                if (TryJoinLiveMp3(key, sourcePath, bitrate, rangeStart, etag, slots) is { } joinedWhileWaiting)
                    return joinedWhileWaiting;
                await Task.WhenAny(slotTask, added).ConfigureAwait(false);
            }

            slotAcquired = await slotTask.ConfigureAwait(false);
        }
        finally
        {
            leaving.Cancel();
            if (!slotAcquired)
                _ = ReleaseLateSlotAsync(slotTask, slots);
        }

        if (!slotAcquired)
        {
            if (TryJoinLiveMp3(key, sourcePath, bitrate, rangeStart, etag, slots) is { } lastChance)
                return lastChance;
            return new LiveMp3OpenResult(LiveMp3Outcome.Busy);
        }

        // Re-check cache and in-flight live sessions now that we hold a slot.
        if (TryTouchCacheHit(cacheFile))
        {
            slots.Release();
            return new LiveMp3OpenResult(LiveMp3Outcome.Cached, CachedFilePath: cacheFile, ETag: etag);
        }

        if (TryJoinLiveMp3(key, sourcePath, bitrate, rangeStart, etag, slots) is { } raced)
        {
            slots.Release();
            return raced;
        }

        return StartLiveMp3(
            key, sourcePath, sourceLength, sourceLastWriteTicks, bitrate, declaredLength,
            rangeStart, cacheFile, etag, slots);
    }

    private static async Task ReleaseLateSlotAsync(Task<bool> slotTask, SemaphoreSlim slots)
    {
        try
        {
            if (await slotTask.ConfigureAwait(false))
                slots.Release();
        }
        catch (OperationCanceledException) { }
    }

    private LiveMp3OpenResult? TryJoinLiveMp3(
        string key, string sourcePath, int bitrate, long rangeStart, string etag, SemaphoreSlim slots)
    {
        LiveMp3Session? session;
        bool trySeekAhead = false;
        lock (_liveLock)
        {
            if (!_liveMp3.TryGetValue(key, out session) || session.Failed)
                return null;

            if (rangeStart > session.Written + Mp3StreamResult.SeekAheadBytes(bitrate) && !session.Ended)
                trySeekAhead = true;
            else
            {
                session.Readers++;
                session.LastUsed = ++_liveUseCounter;
            }
        }

        if (trySeekAhead)
        {
            if (slots.Wait(0))
            {
                var seekResult = StartSeekAheadMp3(sourcePath, bitrate, rangeStart, etag, slots);
                if (seekResult is not null)
                    return seekResult;
                // Fallback to the running session if seek-ahead failed to spawn.
            }

            lock (_liveLock)
            {
                if (!session.Failed && !session.HandleDisposed)
                {
                    session.Readers++;
                    session.LastUsed = ++_liveUseCounter;
                    return new LiveMp3OpenResult(LiveMp3Outcome.Ok, Stream: new LiveMp3Reader(this, session, rangeStart), ETag: etag);
                }
            }
            return null;
        }

        return new LiveMp3OpenResult(LiveMp3Outcome.Ok, Stream: new LiveMp3Reader(this, session, rangeStart), ETag: etag);
    }

    private LiveMp3OpenResult StartLiveMp3(
        string key,
        string sourcePath,
        long sourceLength,
        long sourceLastWriteTicks,
        int bitrate,
        long declaredLength,
        long rangeStart,
        string cacheFile,
        string etag,
        SemaphoreSlim slots)
    {
        string? tmpPath = null;
        SafeFileHandle? handle = null;
        Process? process = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            tmpPath = $"{cacheFile}.{Guid.NewGuid():N}.live.tmp.mp3";
            handle = File.OpenHandle(
                tmpPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete,
                FileOptions.Asynchronous);

            process = StartFfmpegProcess(Mp3StreamResult.Arguments(sourcePath, bitrate, "pipe:1", flushPackets: true));
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(ex, "ffmpeg not found ('{Ffmpeg}'); install ffmpeg or set MusicEnricher:FfmpegPath",
                string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath);
            process?.Dispose();
            handle?.Dispose();
            if (tmpPath is not null) TryDeleteFile(tmpPath);
            slots.Release();
            return new LiveMp3OpenResult(LiveMp3Outcome.Unavailable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Live transcode cache I/O failure for {Path} (mp3@{Bitrate}k)",
                LogSanitizer.ForLog(sourcePath), bitrate);
            process?.Dispose();
            handle?.Dispose();
            if (tmpPath is not null) TryDeleteFile(tmpPath);
            slots.Release();
            return new LiveMp3OpenResult(LiveMp3Outcome.Failed);
        }

        var session = new LiveMp3Session(
            key, cacheFile, tmpPath, sourcePath, sourceLength, sourceLastWriteTicks,
            bitrate, declaredLength, handle);

        TaskCompletionSource announce;
        lock (_liveLock)
        {
            session.Readers = 1;
            session.LastUsed = ++_liveUseCounter;
            _liveMp3[key] = session;
            (announce, _liveSessionAdded) = (_liveSessionAdded, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        announce.SetResult();

        _ = Task.Run(() => PumpLiveMp3Async(session, process, slots));
        return new LiveMp3OpenResult(LiveMp3Outcome.Ok, Stream: new LiveMp3Reader(this, session, rangeStart), ETag: etag);
    }

    private LiveMp3OpenResult? StartSeekAheadMp3(
        string sourcePath, int bitrate, long rangeStart, string etag, SemaphoreSlim slots)
    {
        var frameBytes = Mp3StreamResult.FrameBytes(bitrate);
        var targetFrame = rangeStart / frameBytes;
        var prerollFrames = Math.Min(targetFrame, Mp3StreamResult.SeekPrerollFrames);
        var seekSeconds = (targetFrame - prerollFrames) * (double)Mp3StreamResult.SamplesPerFrame / Mp3StreamResult.SampleRate;
        var skipBytes = prerollFrames * frameBytes + rangeStart % frameBytes;

        Process process;
        try
        {
            process = StartFfmpegProcess(
                Mp3StreamResult.Arguments(sourcePath, bitrate, "pipe:1", seekSeconds: seekSeconds, flushPackets: true));
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(ex, "ffmpeg not found ('{Ffmpeg}'); install ffmpeg or set MusicEnricher:FfmpegPath",
                string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath);
            slots.Release();
            return new LiveMp3OpenResult(LiveMp3Outcome.Unavailable);
        }
        catch
        {
            slots.Release();
            return null;
        }

        return new LiveMp3OpenResult(
            LiveMp3Outcome.Ok,
            Stream: new SeekAheadMp3Stream(process, skipBytes, slots, sourcePath, bitrate, logger),
            ETag: etag);
    }

    private Process StartFfmpegProcess(IReadOnlyList<string> arguments)
    {
        var ffmpeg = string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath;
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private async Task PumpLiveMp3Async(LiveMp3Session session, Process process, SemaphoreSlim slots)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token, _shutdownCts.Token);
        var ct = linked.Token;
        var stderrTask = process.StandardError.ReadToEndAsync();
        var succeeded = false;
        try
        {
            var output = process.StandardOutput.BaseStream;
            // 16 KB chunks (~0.67 s at 192 kbps) keep time-to-first-byte under ~50 ms.
            var buffer = new byte[16 * 1024];
            long written = 0;

            while (true)
            {
                var read = await output.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                var toWrite = (int)Math.Min(read, session.DeclaredLength - written);
                if (toWrite > 0)
                {
                    await RandomAccess.WriteAsync(session.Handle, buffer.AsMemory(0, toWrite), written, ct).ConfigureAwait(false);
                    written += toWrite;
                    session.Publish(written, end: false, failed: false);
                }
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            var frameBytes = Mp3StreamResult.FrameBytes(session.Bitrate);
            var maxShortfall = (long)Mp3StreamResult.MaxPaddingFrames * frameBytes;
            if (process.ExitCode != 0)
            {
                logger.LogWarning(
                    "ffmpeg live mp3 transcode failed for {Path} (mp3@{Bitrate}k, exit {ExitCode}): {Errors}",
                    LogSanitizer.ForLog(session.SourcePath), session.Bitrate, process.ExitCode, stderr);
            }
            else if (session.DeclaredLength - written > maxShortfall)
            {
                logger.LogWarning(
                    "ffmpeg live mp3 transcode ended short for {Path} (mp3@{Bitrate}k, written {Written} of {Declared} bytes)",
                    LogSanitizer.ForLog(session.SourcePath), session.Bitrate, written, session.DeclaredLength);
            }
            else
            {
                if (written < session.DeclaredLength)
                {
                    // Align to a frame boundary before padding with valid silent CBR MP3 frames.
                    var aligned = written - written % frameBytes;
                    var silentFrame = Mp3StreamResult.SilentFrame(session.Bitrate);
                    while (aligned + frameBytes <= session.DeclaredLength)
                    {
                        await RandomAccess.WriteAsync(session.Handle, silentFrame, aligned, CancellationToken.None).ConfigureAwait(false);
                        aligned += frameBytes;
                    }
                    written = aligned;
                    session.Publish(written, end: false, failed: false);
                }

                if (IsSourceStillSame(session.SourcePath, session.SourceLength, session.SourceLastWriteTicks))
                {
                    TryPromoteLiveMp3(session);
                }
                succeeded = true;
            }
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryKillProcess(process);
            logger.LogWarning(ex, "Live mp3 transcode I/O failure for {Path} (mp3@{Bitrate}k)",
                LogSanitizer.ForLog(session.SourcePath), session.Bitrate);
        }
        finally
        {
            process.Dispose();
            slots.Release();

            bool disposeNow;
            lock (_liveLock)
            {
                if (_liveMp3.TryGetValue(session.Key, out var current) && ReferenceEquals(current, session))
                    _liveMp3.Remove(session.Key);
                session.PublishLocked(session.Written, end: true, failed: !succeeded);
                disposeNow = session.Readers == 0 && !session.HandleDisposed;
                if (disposeNow)
                    session.HandleDisposed = true;
            }

            if (disposeNow)
                DisposeLiveSession(session);
        }
    }

    private void TryPromoteLiveMp3(LiveMp3Session session)
    {
        bool promotingRegistered = false;
        try
        {
            lock (_evictionStateLock)
                _promotingPaths.Add(session.CacheFile);
            promotingRegistered = true;

            File.Move(session.TempPath, session.CacheFile, overwrite: true);
            session.Promoted = true;
            TouchLruTimestamp(session.CacheFile);
            ScheduleEvictionIfNeeded(session.CacheFile, session.DeclaredLength);
            promotingRegistered = false;
        }
        catch (IOException)
        {
            // On platforms that reject rename while a reader holds an open handle, promote on close.
            session.PromoteOnClose = true;
        }
        finally
        {
            if (promotingRegistered)
            {
                lock (_evictionStateLock)
                    _promotingPaths.Remove(session.CacheFile);
            }
        }
    }

    private void LeaveLiveMp3(LiveMp3Session session)
    {
        bool disposeNow;
        bool idle;
        long seen;
        lock (_liveLock)
        {
            session.Readers--;
            seen = session.LastUsed = ++_liveUseCounter;
            idle = session.Readers == 0 && !session.Ended;
            disposeNow = session.Readers == 0 && session.Ended && !session.HandleDisposed;
            if (disposeNow)
                session.HandleDisposed = true;
        }

        if (disposeNow)
            DisposeLiveSession(session);
        else if (idle)
            _ = StopLiveIfStillIdleAsync(session, seen);
    }

    private async Task StopLiveIfStillIdleAsync(LiveMp3Session session, long seen)
    {
        try
        {
            await Task.Delay(LiveAbandonAfter, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_liveLock)
        {
            if (session.LastUsed != seen || session.Ended || session.Readers > 0)
                return;
            if (_liveMp3.TryGetValue(session.Key, out var current) && ReferenceEquals(current, session))
                _liveMp3.Remove(session.Key);
        }

        try { session.Stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void DisposeLiveSession(LiveMp3Session session)
    {
        session.Handle.Dispose();
        session.Stop.Dispose();
        if (session.PromoteOnClose && !session.Promoted && !_disposed)
            TryPromoteLiveMp3(session);
        if (!session.Promoted)
            TryDeleteFile(session.TempPath);
    }

    private static bool IsSourceStillSame(string path, long expectedLength, long expectedLastWriteTicks)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == expectedLength && info.LastWriteTimeUtc.Ticks == expectedLastWriteTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private sealed class LiveMp3Session(
        string key,
        string cacheFile,
        string tempPath,
        string sourcePath,
        long sourceLength,
        long sourceLastWriteTicks,
        int bitrate,
        long declaredLength,
        SafeFileHandle handle)
    {
        private readonly Lock _sync = new();
        private long _written;
        private bool _ended;
        private bool _failed;
        private TaskCompletionSource? _grown;

        public string Key => key;
        public string CacheFile => cacheFile;
        public string TempPath => tempPath;
        public string SourcePath => sourcePath;
        public long SourceLength => sourceLength;
        public long SourceLastWriteTicks => sourceLastWriteTicks;
        public int Bitrate => bitrate;
        public long DeclaredLength => declaredLength;
        public SafeFileHandle Handle => handle;
        public CancellationTokenSource Stop { get; } = new();
        public int Readers;
        public long LastUsed;
        public bool Promoted;
        public bool PromoteOnClose;
        public bool HandleDisposed;

        public long Written { get { lock (_sync) return _written; } }
        public bool Ended { get { lock (_sync) return _ended; } }
        public bool Failed { get { lock (_sync) return _failed; } }

        public void Publish(long length, bool end, bool failed)
        {
            TaskCompletionSource? waiting;
            lock (_sync)
            {
                _written = length;
                _ended |= end;
                _failed |= failed;
                (waiting, _grown) = (_grown, null);
            }
            waiting?.SetResult();
        }

        public void PublishLocked(long length, bool end, bool failed) => Publish(length, end, failed);

        public async ValueTask<int> ReadAsync(long position, Memory<byte> buffer, CancellationToken ct)
        {
            while (true)
            {
                long available;
                Task more;
                lock (_sync)
                {
                    if (_failed)
                        return 0;
                    available = _written - position;
                    if (available <= 0 && _ended)
                        return 0;
                    more = available > 0
                        ? Task.CompletedTask
                        : (_grown ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }

                if (available > 0)
                    return await RandomAccess.ReadAsync(
                        handle, buffer[..(int)Math.Min(buffer.Length, available)], position, ct).ConfigureAwait(false);

                await more.WaitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private sealed class LiveMp3Reader(TranscodeCacheService owner, LiveMp3Session session, long position) : Stream
    {
        private int _left;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty)
                return 0;
            var read = await session.ReadAsync(position, buffer, ct).ConfigureAwait(false);
            position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _left, 1) == 0)
                owner.LeaveLiveMp3(session);
            base.Dispose(disposing);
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

    private sealed class SeekAheadMp3Stream(
        Process process,
        long skipBytes,
        SemaphoreSlim slots,
        string sourcePath,
        int bitrate,
        ILogger logger) : Stream
    {
        private readonly Stream _output = process.StandardOutput.BaseStream;
        private readonly Task<string> _stderr = process.StandardError.ReadToEndAsync();
        private long _toSkip = skipBytes;
        private int _disposed;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty)
                return 0;
            while (_toSkip > 0)
            {
                var skipped = await _output.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _toSkip)], ct).ConfigureAwait(false);
                if (skipped == 0)
                    return 0;
                _toSkip -= skipped;
            }
            return await _output.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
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
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                var stopped = !process.HasExited;
                if (stopped)
                    TryKillProcess(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
                var errors = (await _stderr.ConfigureAwait(false)).Trim();
                if (!stopped && process.ExitCode != 0)
                    logger.LogWarning(
                        "ffmpeg seek-ahead mp3 transcode failed for {Path} (mp3@{Bitrate}k, exit {ExitCode}): {Errors}",
                        LogSanitizer.ForLog(sourcePath), bitrate, process.ExitCode, errors);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            finally
            {
                process.Dispose();
                slots.Release();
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
                return Mp3StreamResult.Arguments(sourcePath, bitrate, outputPath);
            default:
                throw new ArgumentException($"Unsupported transcode format: {format}", nameof(format));
        }

        return args;
    }

    internal static string CacheKey(string sourcePath, long length, long lastWriteTicks, StreamFormat format, int bitrate) =>
        string.Join('|', sourcePath, length, lastWriteTicks,
            format == StreamFormat.Mp3 ? "mp3-cbr2" : format.ToString().ToLowerInvariant(),
            bitrate);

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
