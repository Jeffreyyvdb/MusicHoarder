using Microsoft.Extensions.Options;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Storage;

namespace MusicHoarder.Api.Audio;

/// <summary>
/// The decoder behind <c>?format=wav</c>: runs each decode at full speed into a file on disk, and serves
/// every listener of that song from the file while it grows and afterwards.
///
/// <para>
/// A decode slot is therefore held for the second or so a decode takes, not for as long as someone
/// listens. Streaming straight from ffmpeg held it for the whole connection, so sixteen paused players
/// used up the server and everyone after them got a 503. When more songs start at once than there are
/// slots, their decodes take turns (<see cref="DecodeSlots"/>).
/// </para>
/// <para>
/// A file normally holds the whole song. A listener who starts more than <see cref="SeekAheadBytes"/>
/// past what is decoded gets a second file that begins at that point, so a seek deep into a long mix does
/// not wait for everything before it.
/// </para>
/// <para>
/// When the cache has no room (or no directory), a listener is streamed straight from ffmpeg and does
/// hold a slot throughout.
/// </para>
/// </summary>
public sealed class CachedPcmDecoder : IPcmDecoder, IHostedService, IDisposable
{
    private const long BytesPerSecond = WavStreamResult.SampleRate * WavStreamResult.BlockAlign;

    /// <summary>
    /// How far past the decoded part a listener may start and still wait for it: two minutes of audio,
    /// well under a second of decoding.
    /// </summary>
    internal const long SeekAheadBytes = 120 * BytesPerSecond;

    /// <summary>What the cache leaves free on its disk, which it may share with the database.</summary>
    internal const long MinFreeBytes = 5L << 30;

    /// <summary>
    /// The part of the cache share-link visitors may fill, as a divisor: they are anonymous, and must not
    /// be able to push the library's listeners out of it.
    /// </summary>
    internal const int ShareFraction = 4;

    private static readonly TimeSpan WriteFailurePause = TimeSpan.FromMinutes(1);

    private readonly IPcmSource source;
    private readonly IStorageVolumeProbe volume;
    private readonly ILogger<CachedPcmDecoder> logger;
    private readonly string? directory;
    private readonly long maxBytes;

    // Guards everything below, and the mutable state of each Entry.
    private readonly Lock sync = new();
    private readonly HashSet<Entry> onDisk = [];
    private readonly Dictionary<AudioFileVersion, List<Entry>> joinable = [];
    private TaskCompletionSource entryAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long useCounter;
    private long pausedUntil = long.MinValue;
    private long nextFullWarning = long.MinValue;
    private bool disposed;

    public CachedPcmDecoder(
        IPcmSource source, IStorageVolumeProbe volume, IOptions<MusicEnricherOptions> options, ILogger<CachedPcmDecoder> logger)
    {
        this.source = source;
        this.volume = volume;
        this.logger = logger;
        maxBytes = (long)options.Value.StreamDecodeCacheMaxMegabytes << 20;
        directory = maxBytes == 0 ? null : StreamCacheDirectory.Prepare(
            StreamCacheDirectory.Candidates(options.Value.StreamDecodeCacheDirectory), logger);
        if (directory is null && maxBytes > 0)
            logger.LogWarning("No disk directory to cache decoded audio in; every converted stream will hold a decode slot. Set MusicEnricher:StreamDecodeCacheDirectory");
    }

    /// <summary>How long a decode nobody reads any more goes on. Players drop and reopen connections all the time.</summary>
    internal TimeSpan AbandonAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Disk space the cache has claimed, including what running decodes have yet to write.</summary>
    internal long ClaimedBytes
    {
        get { lock (sync) return onDisk.Sum(e => e.Claimed); }
    }

    /// <summary>One decode and its file. Mutable state is guarded by <see cref="sync"/>.</summary>
    private sealed class Entry(AudioFileVersion version, DecodePool pool, DecodedFile file)
    {
        public AudioFileVersion Version => version;
        public DecodePool Pool => pool;
        public DecodedFile File => file;
        public CancellationTokenSource Stop { get; } = new();
        public int Readers;
        public bool Decoding = true;
        public long LastUsed;

        public long Claimed => Decoding ? File.Capacity : File.Written;
    }

    public Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct) =>
        source.CountFramesAsync(path, pool, ct);

    public async Task<Stream?> OpenAsync(DecodeRequest request, CancellationToken ct)
    {
        var version = AudioFileVersion.Of(request.Path);
        var startByte = request.StartFrame * WavStreamResult.BlockAlign;
        if (TryJoin(version, startByte, SeekAheadBytes) is { } nearby)
            return nearby;

        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var slot = source.Slots(request.Pool).TakeAsync(request.MaxWait, leaving.Token);
        try
        {
            // While no slot is free, a decode someone else started serves just as well, however far
            // behind this listener's position it still is.
            while (!slot.IsCompleted)
            {
                Task added;
                lock (sync)
                    added = entryAdded.Task;
                if (TryJoin(version, startByte, long.MaxValue) is { } joined)
                    return joined;
                await Task.WhenAny(slot, added);
            }
            var taken = await slot;
            slot = Task.FromResult<DecodeSlot?>(null);
            return taken is null
                ? TryJoin(version, startByte, long.MaxValue)
                : Start(version, startByte, request, taken);
        }
        finally
        {
            leaving.Cancel();
            _ = ReturnSlotAsync(slot);
        }

        static async Task ReturnSlotAsync(Task<DecodeSlot?> slot)
        {
            try { (await slot)?.Dispose(); }
            catch (OperationCanceledException) { }
        }
    }

    private Reader? TryJoin(AudioFileVersion version, long startByte, long maxWaitBytes)
    {
        lock (sync)
            return Join(version, startByte, maxWaitBytes);
    }

    private Reader? Join(AudioFileVersion version, long startByte, long maxWaitBytes)
    {
        if (!joinable.TryGetValue(version, out var entries))
            return null;
        var nearest = entries
            .Where(e => e.File.StartByte <= startByte)
            .Select(e => (Entry: e, Wait: e.Decoding ? Math.Max(0, startByte - e.File.StartByte - e.File.Written) : 0))
            .Where(e => e.Wait <= maxWaitBytes)
            .OrderBy(e => e.Wait)
            .FirstOrDefault();
        return nearest.Entry is null ? null : Read(nearest.Entry, startByte);
    }

    private Reader Read(Entry entry, long startByte)
    {
        entry.Readers++;
        entry.LastUsed = ++useCounter;
        return new Reader(this, entry, startByte);
    }

    /// <summary>Starts a decode with <paramref name="slot"/>, which this takes over.</summary>
    private Stream Start(AudioFileVersion version, long startByte, DecodeRequest request, DecodeSlot slot)
    {
        // From the top, unless that is far from where the listener wants to be; then from a whole second,
        // which keeps a resampled source on the same 48 kHz grid as a decode from the top.
        var fileStart = startByte <= SeekAheadBytes ? 0 : startByte / BytesPerSecond * BytesPerSecond;
        var capacity = request.Frames * WavStreamResult.BlockAlign - fileStart;
        Entry? entry = null;
        Reader? reader;
        List<Entry> evicted = [];
        lock (sync)
        {
            reader = Join(version, startByte, SeekAheadBytes);
            if (reader is null && MakeRoom(request.Pool, capacity, evicted) && CreateFile(fileStart, capacity) is { } file)
            {
                entry = new Entry(version, request.Pool, file);
                onDisk.Add(entry);
                if (!joinable.TryGetValue(version, out var entries))
                    joinable[version] = entries = [];
                entries.Add(entry);
                reader = Read(entry, startByte);
            }
        }
        evicted.ForEach(e => e.File.Dispose());

        if (reader is not null && entry is null)
        {
            slot.Dispose();
            return reader;
        }
        if (reader is null || entry is null)
            return source.Start(request.Path, request.StartFrame, slot);

        Stream pcm;
        try
        {
            pcm = source.Start(request.Path, fileStart / WavStreamResult.BlockAlign, slot);
        }
        catch
        {
            Finish(entry, keep: false);
            reader.Dispose();
            throw;
        }
        _ = Task.Run(() => DecodeAsync(entry, pcm, slot), CancellationToken.None);

        TaskCompletionSource announce;
        lock (sync)
            (announce, entryAdded) = (entryAdded, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        announce.SetResult();
        return reader;
    }

    private async Task DecodeAsync(Entry entry, Stream pcm, DecodeSlot slot)
    {
        var keep = false;
        try
        {
            await using (pcm)
                await entry.File.FillAsync(pcm, slot, entry.Stop.Token);
            entry.File.End();
            // One far short failed, and one of a file replaced meanwhile may mix two versions: neither
            // is worth giving to the next listener.
            keep = entry.File.Capacity - entry.File.Written <= WavStreamResult.MaxPaddingBytes
                && IsStillOnDisk(entry.Version);
        }
        catch (OperationCanceledException)
        {
            // Nobody was listening any more.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Pause(ex);
        }
        finally
        {
            Finish(entry, keep);
        }
    }

    private static bool IsStillOnDisk(AudioFileVersion version)
    {
        try { return AudioFileVersion.Of(version.Path) == version; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void Finish(Entry entry, bool keep)
    {
        entry.File.End();
        bool unused;
        lock (sync)
        {
            entry.Decoding = false;
            if (!keep || disposed)
                StopOffering(entry);
            unused = TakeIfUnused(entry);
        }
        if (unused)
            entry.File.Dispose();
    }

    private void Leave(Entry entry)
    {
        bool unused, idle;
        long seen;
        lock (sync)
        {
            entry.Readers--;
            seen = entry.LastUsed = ++useCounter;
            idle = entry is { Readers: 0, Decoding: true };
            unused = TakeIfUnused(entry);
        }
        if (unused)
            entry.File.Dispose();
        if (idle)
            _ = StopIfStillIdleAsync(entry, seen);
    }

    private async Task StopIfStillIdleAsync(Entry entry, long seen)
    {
        await Task.Delay(AbandonAfter);
        lock (sync)
        {
            if (entry.LastUsed != seen || !entry.Decoding)
                return;
            StopOffering(entry);
        }
        entry.Stop.Cancel();
    }

    private void StopOffering(Entry entry)
    {
        if (joinable.TryGetValue(entry.Version, out var entries) && entries.Remove(entry) && entries.Count == 0)
            joinable.Remove(entry.Version);
    }

    /// <summary>Whether the file has neither a decode, nor a reader, nor a chance of another. The caller then disposes it.</summary>
    private bool TakeIfUnused(Entry entry) =>
        entry is { Decoding: false, Readers: 0 }
        && !(joinable.TryGetValue(entry.Version, out var entries) && entries.Contains(entry))
        && onDisk.Remove(entry);

    /// <summary>
    /// Claims <paramref name="bytes"/>, moving the least recently used files nobody is reading to
    /// <paramref name="evicted"/> (for the caller to delete outside the lock) until they fit. Evicts
    /// nothing when they cannot.
    /// </summary>
    private bool MakeRoom(DecodePool pool, long bytes, List<Entry> evicted)
    {
        if (directory is null || disposed || Environment.TickCount64 < pausedUntil)
            return false;

        var poolClaimed = onDisk.Where(e => e.Pool == pool).Sum(e => e.Claimed);
        var claimed = onDisk.Sum(e => e.Claimed);
        var free = (volume.Probe(directory)?.FreeBytes ?? long.MaxValue) - MinFreeBytes
            - onDisk.Where(e => e.Decoding).Sum(e => e.File.Capacity - e.File.Written);
        // A share of what the cache can really have: on a small disk that is less than its maximum.
        var usable = free < maxBytes - claimed ? claimed + free : maxBytes;
        var poolMax = pool == DecodePool.Share ? usable / ShareFraction : maxBytes;

        var idle = onDisk.Where(e => e is { Readers: 0, Decoding: false }).OrderBy(e => e.LastUsed).ToList();
        var chosen = new List<Entry>();
        Choose(idle.Where(e => e.Pool == pool), () => poolClaimed + bytes <= poolMax);
        Choose(idle.Except(chosen).ToList(), () => claimed + bytes <= maxBytes && bytes <= free);
        if (poolClaimed + bytes > poolMax || claimed + bytes > maxBytes || bytes > free)
        {
            WarnFull();
            return false;
        }
        foreach (var entry in chosen)
        {
            StopOffering(entry);
            onDisk.Remove(entry);
        }
        evicted.AddRange(chosen);
        return true;

        void Choose(IEnumerable<Entry> from, Func<bool> fits)
        {
            foreach (var entry in from)
            {
                if (fits())
                    return;
                chosen.Add(entry);
                claimed -= entry.Claimed;
                free += entry.Claimed;
                if (entry.Pool == pool)
                    poolClaimed -= entry.Claimed;
            }
        }
    }

    private DecodedFile? CreateFile(long startByte, long capacity)
    {
        try
        {
            return new DecodedFile(StreamCacheDirectory.NewFile(directory!), startByte, capacity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Pause(ex);
            return null;
        }
    }

    /// <summary>The disk refused a write, so stream straight from ffmpeg for a while instead of failing every listener.</summary>
    private void Pause(Exception ex)
    {
        logger.LogWarning(ex, "Could not cache decoded audio in {Directory}; not caching for {Pause}",
            LogSanitizer.ForLog(directory), WriteFailurePause);
        lock (sync)
            pausedUntil = Environment.TickCount64 + (long)WriteFailurePause.TotalMilliseconds;
    }

    private void WarnFull()
    {
        if (Environment.TickCount64 < nextFullWarning)
            return;
        nextFullWarning = Environment.TickCount64 + 60_000;
        logger.LogWarning(
            "No room to cache decoded audio ({Files} files, {Claimed} of {Max} MB, at least {MinFree} MB kept free on the disk); this stream holds a decode slot",
            onDisk.Count, onDisk.Sum(e => e.Claimed) >> 20, maxBytes >> 20, MinFreeBytes >> 20);
    }

    /// <summary>Being a hosted service only makes the constructor, and so its clean-up after a crash, run at startup.</summary>
    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        List<Entry> unused, decoding;
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            joinable.Clear();
            decoding = onDisk.Where(e => e.Decoding).ToList();
            unused = onDisk.ToList().Where(TakeIfUnused).ToList();
        }
        decoding.ForEach(e => e.Stop.Cancel());
        unused.ForEach(e => e.File.Dispose());
    }

    /// <summary>One listener's view of a decoded file; its file is not evicted until this is disposed.</summary>
    private sealed class Reader(CachedPcmDecoder cache, Entry entry, long position) : Stream
    {
        private bool left;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = buffer.IsEmpty ? 0 : await entry.File.ReadAsync(position, buffer, ct);
            position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !left)
            {
                left = true;
                cache.Leave(entry);
            }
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
}
