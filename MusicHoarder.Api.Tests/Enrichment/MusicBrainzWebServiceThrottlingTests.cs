using System.Diagnostics;
using System.Net;
using System.Text;
using MusicHoarder.Api.Enrichment;
using static MusicHoarder.Api.Tests.Enrichment.MusicBrainzTestService;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// Pins how the MusicBrainz client stays clear of the service's sliding-window rate limit: requests
/// are spaced wider than one second, and an ISRC MusicBrainz does not know is not asked for again.
/// The gate and the missing-ISRC set are shared by every instance, so each test uses its own ISRCs.
/// </summary>
public class MusicBrainzWebServiceThrottlingTests
{
    [Fact]
    public async Task LookupByIsrc_AfterA404_DoesNotQueryTheSameIsrcAgain()
    {
        var handler = new RecordingHandler(HttpStatusCode.NotFound, """{ "error": "Not Found" }""");
        var service = CreateService(handler);

        Assert.Null(await service.LookupByIsrcAsync("QZ-TST-26-00001"));
        // Same ISRC in its normalized spelling: still known missing.
        Assert.Null(await service.LookupByIsrcAsync("qztst2600001"));
        // A fresh service instance shares the cache (the service is transient in DI).
        Assert.Null(await CreateService(handler).LookupByIsrcAsync("QZTST2600001"));

        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task LookupByIsrc_AfterAServerError_QueriesAgain()
    {
        var handler = new RecordingHandler(HttpStatusCode.InternalServerError, "{}");
        var service = CreateService(handler);

        Assert.Null(await service.LookupByIsrcAsync("QZTST2600002"));
        Assert.Null(await service.LookupByIsrcAsync("QZTST2600002"));

        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task LookupByIsrc_AfterARateLimit_QueriesAgain()
    {
        var handler = new RecordingHandler(HttpStatusCode.ServiceUnavailable, "{}");
        var service = CreateService(handler);

        await Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.LookupByIsrcAsync("QZTST2600003"));
        await Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.LookupByIsrcAsync("QZTST2600003"));

        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Requests_AreSpacedWiderThanOneSecond()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{ "recordings": [] }""");
        var service = CreateService(handler);

        // Concurrent callers share the one gate, as parallel enrichment workers do.
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => service.SearchAsync("Artist", $"Song {i}", 5)));

        // The whole run, not each gap: a busy machine can record one request late and so shorten the
        // gap after it, but it can only make the run longer.
        Assert.Equal(3, handler.Requests);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(2.1), $"three requests took {clock.Elapsed}");
    }

    [Fact]
    public void RequestInterval_StaysUnderTheConfiguredRate()
    {
        Assert.True(MusicBrainzWebService.RequestInterval(1) > TimeSpan.FromSeconds(1));
        Assert.True(MusicBrainzWebService.RequestInterval(2) > TimeSpan.FromSeconds(0.5));
        // Out-of-range values never mean "no spacing".
        Assert.Equal(MusicBrainzWebService.RequestInterval(1), MusicBrainzWebService.RequestInterval(0));
    }

    private sealed class RecordingHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
