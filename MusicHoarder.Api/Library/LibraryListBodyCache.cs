using System.Buffers;
using System.IO.Compression;
using Microsoft.Net.Http.Headers;

namespace MusicHoarder.Api.Library;

/// <summary>
/// The last body each list variant was sent with, under the tag it was sent with. A client that
/// sends no <c>If-None-Match</c> (every cold start: the web app keeps its tags in memory only) used
/// to have the whole list read, sorted, projected and serialised again even when nothing had
/// changed; it now gets these bytes back for the price of the change stamp.
///
/// <para>
/// A body is returned only for the exact tag it was stored under, and the tag is the change stamp
/// folded with the path and query string — the same equality a <c>304</c> relies on, so this can
/// never answer with anything a 304 would not have vouched for. The stamp names the caller and this
/// process, so two accounts never share a body. A slot is one caller's one variant (path and query);
/// a newer tag replaces the slot's body, so memory is one body per list a caller asks for, bounded
/// by <see cref="MaxBytes"/> and <see cref="MaxVariantsPerCaller"/>.
/// </para>
///
/// <para>
/// Requests for the same slot and tag that arrive while its body is being built wait for that one.
/// </para>
/// </summary>
public sealed class LibraryListBodyCache
{
    /// <summary>
    /// Compressed bytes held. <c>GET /songs</c> for a 30,000-song library is 48 MB of JSON and 5.4 MB
    /// here. Held as JSON, the lists of three such accounts pushed each other out on every request.
    /// </summary>
    internal const long MaxBytes = 96L * 1024 * 1024;

    /// <summary>
    /// Variants held per caller. The apps ask for a handful, but any query string makes one, so without
    /// a limit one account could fill the cache with small bodies nobody asks for again.
    /// </summary>
    internal const int MaxVariantsPerCaller = 8;

    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Caller, string Variant), Entry> _slots = [];
    private readonly Dictionary<(Guid Caller, string Variant, EntityTagHeaderValue Tag), Task<Body?>> _rendering = [];
    private long _bytes;
    private long _clock;

    /// <param name="Brotli">The JSON as the list wrote it, compressed.</param>
    /// <param name="PlainLength">Its length before that, for a client that does not take Brotli.</param>
    public sealed record Body(byte[] Brotli, long PlainLength, string? ContentType);

    /// <summary>
    /// Compresses a list while it is written, so its JSON is never in memory whole. Quality 1, as in
    /// the frontend proxy: a tenth of the size, in a third of the time quality 4 takes.
    /// </summary>
    internal sealed class Compressor : Stream
    {
        /// <summary>
        /// At quality 1 each write is compressed on its own, up to the 4 MB window. The JSON writer
        /// writes and flushes in small pieces, which would cost much of the ratio.
        /// </summary>
        private const int BlockBytes = 4 * 1024 * 1024;

        private readonly MemoryStream _output = new();
        private readonly BrotliStream _brotli;
        private byte[] _block = ArrayPool<byte>.Shared.Rent(BlockBytes);
        private int _held;
        private long _plainLength;

        public Compressor() =>
            _brotli = new BrotliStream(_output, new BrotliCompressionOptions { Quality = 1 }, leaveOpen: true);

        public Body Finish(string? contentType)
        {
            _brotli.Write(_block, 0, _held);
            _brotli.Dispose();
            return new Body(_output.ToArray(), _plainLength, contentType);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _plainLength += buffer.Length;
            while (!buffer.IsEmpty)
            {
                var taken = Math.Min(buffer.Length, BlockBytes - _held);
                buffer[..taken].CopyTo(_block.AsSpan(_held));
                buffer = buffer[taken..];
                _held += taken;
                if (_held == BlockBytes)
                {
                    _brotli.Write(_block, 0, _held);
                    _held = 0;
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            if (disposing && _block.Length > 0)
            {
                _brotli.Dispose();
                ArrayPool<byte>.Shared.Return(_block);
                _block = [];
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Entry(EntityTagHeaderValue tag, Body body, long lastUsed)
    {
        public EntityTagHeaderValue Tag { get; } = tag;
        public Body Body { get; } = body;
        public long LastUsed { get; set; } = lastUsed;
    }

    /// <summary>
    /// The body for exactly this tag: the one held, the one another request is building right now, or
    /// else the one <paramref name="render"/> builds. Null when <paramref name="render"/> gave none,
    /// which is not kept.
    /// </summary>
    /// <param name="ct">The request's own token: <paramref name="render"/> stops when it is cancelled.</param>
    public async Task<Body?> GetOrRenderAsync(
        Guid caller, string variant, EntityTagHeaderValue tag, Func<Task<Body?>> render, CancellationToken ct)
    {
        var key = (caller, variant, tag);
        var mine = new TaskCompletionSource<Body?>(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            Task<Body?>? other;
            lock (_gate)
            {
                if (_slots.TryGetValue((caller, variant), out var entry) && entry.Tag.Equals(tag))
                {
                    entry.LastUsed = ++_clock;
                    return entry.Body;
                }

                if (!_rendering.TryGetValue(key, out other))
                {
                    _rendering[key] = mine.Task;
                    break;
                }
            }

            try
            {
                if (await other.WaitAsync(ct) is { } shared)
                    return shared;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The client whose request was building it left. One of those still waiting takes over.
                continue;
            }

            // It failed. Taking turns would make the last in line wait for every failure before its own.
            return await render();
        }

        Body? body = null;
        try
        {
            body = await render();
            if (body is not null)
                Set(caller, variant, tag, body);
            return body;
        }
        finally
        {
            lock (_gate)
                _rendering.Remove(key);
            if (body is null && ct.IsCancellationRequested)
                mine.SetCanceled(ct);
            else
                mine.SetResult(body);
        }
    }

    private void Set(Guid caller, string variant, EntityTagHeaderValue tag, Body body)
    {
        if (body.Brotli.Length > MaxBytes)
            return;

        lock (_gate)
        {
            var key = (caller, variant);
            if (_slots.Remove(key, out var previous))
                _bytes -= previous.Body.Brotli.Length;

            if (_slots.Keys.Count(k => k.Caller == caller) >= MaxVariantsPerCaller)
                RemoveOldest(_slots.Where(s => s.Key.Caller == caller));
            while (_bytes + body.Brotli.Length > MaxBytes && _slots.Count > 0)
                RemoveOldest(_slots);

            _slots[key] = new Entry(tag, body, ++_clock);
            _bytes += body.Brotli.Length;
        }
    }

    private void RemoveOldest(IEnumerable<KeyValuePair<(Guid Caller, string Variant), Entry>> among)
    {
        var oldest = among.MinBy(s => s.Value.LastUsed);
        _slots.Remove(oldest.Key);
        _bytes -= oldest.Value.Body.Brotli.Length;
    }
}
