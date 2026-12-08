using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Tests.Catalog;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// Invariants of the catalog audio paths. <c>invariants/audio/catalog_expiry.py</c> proves the
/// expiry arithmetic for every instant; the first test cross-checks that model against the real function.
/// </summary>
public sealed class CatalogInvariantTests
{
    private static readonly DateTimeOffset Base = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_url_is_cached_until_two_minutes_before_its_expire_and_at_most_an_hour_for_every_second_within_two_hours()
    {
        var cases = 0;
        foreach (var fraction in new[] { 0L, 1L, TimeSpan.TicksPerSecond / 2, TimeSpan.TicksPerSecond - 1 })
        {
            var now = Base.AddTicks(fraction);
            for (var secondsLeft = -7_200; secondsLeft <= 7_200; secondsLeft++)
            {
                var expire = Base.ToUnixTimeSeconds() + secondsLeft;
                var url = $"https://rr3.googlevideo.com/videoplayback?id=9&expire={expire}&mime=audio%2Fmp4";
                var lifetime = AudioUrlExpiry.CacheLifetime(url, now);
                var left = DateTimeOffset.FromUnixTimeSeconds(expire) - now - TimeSpan.FromMinutes(2);
                var expected = left <= TimeSpan.Zero ? TimeSpan.Zero : left < TimeSpan.FromHours(1) ? left : TimeSpan.FromHours(1);
                Assert.True(lifetime == expected, $"expire in {secondsLeft}s at +{fraction} ticks: {lifetime}, model {expected}");
                Assert.True(lifetime >= TimeSpan.Zero && lifetime <= TimeSpan.FromHours(1), $"{lifetime} out of [0, 1h]");
                if (lifetime > TimeSpan.Zero)
                    Assert.True(now + lifetime <= DateTimeOffset.FromUnixTimeSeconds(expire) - TimeSpan.FromMinutes(2), $"cached past expire for {secondsLeft}s");
                cases++;
            }
        }
        foreach (var unreadable in new[] { "expire=", "expire=-1", "expire=0", "expire=253402300800", "expire=1e9", "expire=1&expire=2", "id=1" })
        {
            Assert.Equal(TimeSpan.FromMinutes(15), AudioUrlExpiry.CacheLifetime($"https://rr3.googlevideo.com/videoplayback?{unreadable}", Base));
            cases++;
        }
        Assert.Equal(4 * 14_401 + 7, cases);
    }

    private sealed class ChunkedStream(byte[] data, int chunk) : Stream
    {
        private int position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunk), data.Length - position);
            Array.Copy(data, position, buffer, offset, n);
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

    [Fact]
    public async Task A_clip_is_returned_whole_exactly_when_it_fits_the_cap()
    {
        var cases = 0;
        var scenarios = new List<(int Cap, int Length)>();
        for (var cap = 0; cap <= 40; cap++)
            for (var length = 0; length <= cap + 20; length++)
                scenarios.Add((cap, length));
        const int Real = CatalogPreviewService.MaxClipBytes;
        foreach (var length in new[] { Real - 1, Real, Real + 1, Real + 16 * 1024 })
            scenarios.Add((Real, length));

        foreach (var (cap, length) in scenarios)
        {
            var data = Enumerable.Range(0, length).Select(i => (byte)(i * 7 + 3)).ToArray();
            foreach (var chunk in cap == Real ? new[] { 1_000, 16 * 1024, 64 * 1024 } : new[] { 1, 2, 3, 7, 16 * 1024 })
            {
                var read = await CatalogPreviewService.ReadCappedAsync(new ChunkedStream(data, chunk), cap, CancellationToken.None);
                if (length <= cap)
                    Assert.True(read is not null && read.AsSpan().SequenceEqual(data), $"cap {cap}, {length} bytes in {chunk}-byte reads: not returned whole");
                else
                    Assert.True(read is null, $"cap {cap}, {length} bytes in {chunk}-byte reads: returned {read?.Length} bytes over the cap");
                cases++;
            }
        }
        Assert.True(cases > 6_000, $"only {cases} cases");
    }

    private static readonly HttpStatusCode[] Upstream =
        [HttpStatusCode.OK, HttpStatusCode.PartialContent, HttpStatusCode.RequestedRangeNotSatisfiable,
         HttpStatusCode.Forbidden, HttpStatusCode.Gone, HttpStatusCode.NotFound, HttpStatusCode.InternalServerError];

    [Fact]
    public async Task The_proxy_resolves_at_most_twice_invalidates_only_a_stale_url_and_relays_range_headers_verbatim()
    {
        var cases = 0;
        foreach (var first in Upstream)
            foreach (var second in Upstream)
                foreach (var range in new string?[] { null, "bytes=0-", "bytes=100-199", "bytes=-500" })
                {
                    var statuses = new Queue<HttpStatusCode>([first, second]);
                    var handler = new FakeHandler(_ =>
                    {
                        var status = statuses.Dequeue();
                        var response = CatalogTestData.Response(status, status is HttpStatusCode.OK or HttpStatusCode.PartialContent ? new byte[100] : null);
                        if (status == HttpStatusCode.PartialContent)
                            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(100, 199, 4_000);
                        return response;
                    });
                    var resolver = new FakeResolver(i => CatalogTestData.Audio($"rr{i}.googlevideo.com"));
                    var context = CatalogTestData.ContextWithBody(range);

                    var result = await CatalogAudioProxy.StreamAsync("123", context, resolver, FakeHandler.Client(handler), NullLogger.Instance, CancellationToken.None);

                    var what = $"upstream {(int)first} then {(int)second}, Range {range ?? "none"}";
                    var stale = first is HttpStatusCode.Forbidden or HttpStatusCode.Gone;
                    var last = stale ? second : first;
                    Assert.True(resolver.Resolves == (stale ? 2 : 1), $"{what}: {resolver.Resolves} resolves");
                    Assert.True(resolver.Invalidations == (stale ? 1 : 0), $"{what}: {resolver.Invalidations} invalidations");
                    Assert.True(handler.Requests.Count == resolver.Resolves, $"{what}: {handler.Requests.Count} upstream requests");
                    foreach (var request in handler.Requests)
                        Assert.True((request.Headers.TryGetValues("Range", out var sent) ? string.Join(",", sent) : null) == range, $"{what}: Range not relayed verbatim");

                    if (CatalogHttp.PassThroughStatuses.Contains(last))
                    {
                        Assert.True(context.Response.StatusCode == (int)last, $"{what}: status {context.Response.StatusCode}");
                        Assert.True(context.Response.Headers.CacheControl == "private, no-store", $"{what}: cacheable");
                        if (last == HttpStatusCode.PartialContent)
                            Assert.True(context.Response.Headers.ContentRange == "bytes 100-199/4000" && context.Response.ContentLength == 100
                                && CatalogTestData.BodyOf(context).Length == 100, $"{what}: Content-Range/Length not relayed as sent");
                    }
                    else
                    {
                        Assert.True(result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status502BadGateway }, $"{what}: answered {result}");
                        Assert.True(string.IsNullOrEmpty(context.Response.Headers.ContentRange), $"{what}: a 502 carries a Content-Range");
                    }
                    cases++;
                }
        Assert.Equal(7 * 7 * 4, cases);
    }
}
