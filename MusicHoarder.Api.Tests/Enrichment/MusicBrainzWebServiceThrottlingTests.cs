using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;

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
        var handler = new RecordingHandler(_ => (HttpStatusCode.NotFound, """{ "error": "Not Found" }"""));
        var service = CreateService(handler);

        Assert.Null(await service.LookupByIsrcAsync("QZ-TST-26-00001"));
        // Same ISRC in its normalized spelling: still known missing.
        Assert.Null(await service.LookupByIsrcAsync("qztst2600001"));
        // A fresh service instance shares the cache (the service is transient in DI).
        Assert.Null(await CreateService(handler).LookupByIsrcAsync("QZTST2600001"));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LookupByIsrc_AfterAServerError_QueriesAgain()
    {
        var handler = new RecordingHandler(_ => (HttpStatusCode.InternalServerError, "{}"));
        var service = CreateService(handler);

        Assert.Null(await service.LookupByIsrcAsync("QZTST2600002"));
        Assert.Null(await service.LookupByIsrcAsync("QZTST2600002"));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task LookupByIsrc_AfterARateLimit_QueriesAgain()
    {
        var handler = new RecordingHandler(_ => (HttpStatusCode.ServiceUnavailable, "{}"));
        var service = CreateService(handler);

        await Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.LookupByIsrcAsync("QZTST2600003"));
        await Assert.ThrowsAsync<ProviderRateLimitedException>(() => service.LookupByIsrcAsync("QZTST2600003"));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Requests_AreSpacedWiderThanOneSecond()
    {
        var handler = new RecordingHandler(_ => (HttpStatusCode.OK, """{ "recordings": [] }"""));
        var service = CreateService(handler);

        // Concurrent callers share the one gate, as parallel enrichment workers do.
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => service.SearchAsync("Artist", $"Song {i}", 5)));

        // The whole run, not each gap: a busy machine can record one request late and so shorten the
        // gap after it, but it can only make the run longer.
        Assert.Equal(3, handler.Requests.Count);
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

    private static MusicBrainzWebService CreateService(RecordingHandler handler)
    {
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/"),
        };
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });
        return new MusicBrainzWebService(httpClient, options, NullLogger<MusicBrainzWebService>.Instance);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, (HttpStatusCode Status, string Json)> respond) : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly List<(string Url, DateTime AtUtc)> _requests = [];

        public IReadOnlyList<(string Url, DateTime AtUtc)> Requests
        {
            get { lock (_gate) return _requests.ToList(); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
                _requests.Add((request.RequestUri!.PathAndQuery, DateTime.UtcNow));
            var (status, json) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
