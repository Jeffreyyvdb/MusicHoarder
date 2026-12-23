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
/// by <see cref="MaxBytes"/>.
/// </para>
/// </summary>
public sealed class LibraryListBodyCache
{
    /// <summary>
    /// <c>GET /songs</c> for a 10,000-song library is about 15 MB of JSON, so this holds the lists of
    /// the owner, the demo account and a few members.
    /// </summary>
    internal const long MaxBytes = 96L * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Caller, string Variant), Entry> _slots = [];
    private long _bytes;
    private long _clock;

    /// <param name="Bytes">The JSON as the list wrote it.</param>
    public sealed record Body(byte[] Bytes, string? ContentType)
    {
        private readonly Lazy<byte[]> _brotli = new(() => Compress(Bytes));

        /// <summary>
        /// The body compressed, made by the first client that takes it and kept for the rest. The
        /// frontend proxy compressed it again for every client before, and reading tens of megabytes
        /// at the speed of that compressor was most of what an unchanged list still cost. Quality 1,
        /// as in the proxy: a tenth of the size, in a third of the time quality 4 takes.
        /// </summary>
        public byte[] Brotli => _brotli.Value;

        private static byte[] Compress(byte[] bytes)
        {
            using var output = new MemoryStream(bytes.Length / 8);
            using (var brotli = new BrotliStream(output, new BrotliCompressionOptions { Quality = 1 }, leaveOpen: true))
                brotli.Write(bytes);
            return output.ToArray();
        }
    }

    private sealed class Entry(EntityTagHeaderValue tag, Body body, long lastUsed)
    {
        public EntityTagHeaderValue Tag { get; } = tag;
        public Body Body { get; } = body;
        public long LastUsed { get; set; } = lastUsed;
    }

    public bool TryGet(Guid caller, string variant, EntityTagHeaderValue tag, out Body body)
    {
        lock (_gate)
        {
            if (_slots.TryGetValue((caller, variant), out var entry) && entry.Tag.Equals(tag))
            {
                entry.LastUsed = ++_clock;
                body = entry.Body;
                return true;
            }
        }

        body = null!;
        return false;
    }

    public void Set(Guid caller, string variant, EntityTagHeaderValue tag, Body body)
    {
        if (body.Bytes.Length > MaxBytes)
            return;

        lock (_gate)
        {
            var key = (caller, variant);
            if (_slots.Remove(key, out var previous))
                _bytes -= previous.Body.Bytes.Length;

            while (_bytes + body.Bytes.Length > MaxBytes && _slots.Count > 0)
            {
                var oldest = _slots.MinBy(s => s.Value.LastUsed);
                _slots.Remove(oldest.Key);
                _bytes -= oldest.Value.Body.Bytes.Length;
            }

            _slots[key] = new Entry(tag, body, ++_clock);
            _bytes += body.Bytes.Length;
        }
    }
}
