using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class LrcLibServiceTests
{
    private const string LyricsJson = """
        {"id":36178369,"trackName":"RUBBERZ","artistName":"Fenix Flexin","instrumental":false,
         "plainLyrics":"plain words","syncedLyrics":"[00:01.00] synced words"}
        """;

    [Fact]
    public async Task FetchLyricsAsync_SoloArtist_ResolvesViaExactGetWithoutFallback()
    {
        var getCalls = 0;
        var handler = new RoutingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/get"))
            {
                getCalls++;
                return Json(LyricsJson);
            }
            return Json("[]");
        });

        var song = Song("RUBBERZ", "Fenix Flexin", 174);

        var result = await CreateService(handler).FetchLyricsAsync(song);

        Assert.NotNull(result);
        // A single artist credit yields one candidate, so the exact /get is hit exactly once and no
        // search fallback is needed.
        Assert.Equal(1, getCalls);
    }

    // --- Duration gating on the /search fallback ---
    //
    // /api/get is handed a &duration= and LRCLIB enforces it. /api/search is keyed on track name alone, so it
    // returns live cuts, sped-up edits and extended mixes of the same song — the right words on a clock that
    // has nothing to do with our audio. That is the single biggest source of lyrics whose timestamps are
    // wildly off, and it is free to prevent.

    private static string Entry(int id, double duration, string synced) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $$"""
          {"id":{{id}},"trackName":"RUBBERZ","artistName":"Fenix Flexin","instrumental":false,
           "duration":{{duration}},"plainLyrics":"plain words","syncedLyrics":"{{synced}}"}
          """);

    [Fact]
    public async Task FetchLyricsAsync_SearchHitForADifferentLengthRecording_IsRejected()
    {
        // The only hit is a 5:20 live version of our 2:54 track. Its lyrics are right and its timing is not.
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/search")
            ? Json($"[{Entry(1, 320, "[00:01.00] live version")}]")
            : NotFound());

        Assert.Null(await CreateService(handler).FetchLyricsAsync(Song("RUBBERZ", "Fenix Flexin", 174)));
    }

    [Fact]
    public async Task FetchLyricsAsync_SearchPrefersTheEntryClosestToOurLength()
    {
        // A remix, our recording, and a radio edit all come back. Only one was timed against our audio.
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/search")
            ? Json($"[{Entry(1, 320, "[00:01.00] remix")},{Entry(2, 175, "[00:01.00] ours")},{Entry(3, 140, "[00:01.00] radio edit")}]")
            : NotFound());

        var result = await CreateService(handler).FetchLyricsAsync(Song("RUBBERZ", "Fenix Flexin", 174));

        Assert.Equal(2, result!.LrclibId);
        Assert.Equal("[00:01.00] ours", result.SyncedLyrics);
        Assert.Equal(175, result.DurationSeconds);
    }

    [Fact]
    public async Task FetchLyricsAsync_SearchHitsWithNoDurationAtAll_AreStillAccepted()
    {
        // Absence of evidence is not evidence: an entry that simply omits the field must not be discarded
        // over it. The stored-lyrics timing check downstream still gets its say.
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/search")
            ? Json($"[{LyricsJson}]")
            : NotFound());

        var result = await CreateService(handler).FetchLyricsAsync(Song("RUBBERZ", "Fenix Flexin", 174));

        Assert.NotNull(result);
        Assert.Null(result!.DurationSeconds);
    }

    private const string NullDurationEntry = """
        {"id":7,"trackName":"RUBBERZ","artistName":"Fenix Flexin","instrumental":false,
         "duration":null,"plainLyrics":"plain words","syncedLyrics":"[00:01.00] no length"}
        """;

    [Fact]
    public async Task FetchLyricsAsync_ASearchEntryWithNullDuration_DoesNotDiscardTheOthers()
    {
        // LRCLIB answers "duration": null on some entries. One of those must not sink the whole list.
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/search")
            ? Json($"[{NullDurationEntry},{Entry(2, 175, "[00:01.00] ours")}]")
            : NotFound());

        var result = await CreateService(handler).FetchLyricsAsync(Song("RUBBERZ", "Fenix Flexin", 174));

        Assert.Equal(2, result!.LrclibId);
        Assert.Equal(175, result.DurationSeconds);
    }

    [Fact]
    public async Task GetEntryAsync_AnEntryWithNullDurationIsRead()
    {
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath == "/api/get/7" ? Json(NullDurationEntry) : NotFound());

        var entry = await CreateService(handler).GetEntryAsync(7);

        Assert.Equal("[00:01.00] no length", entry!.SyncedLyrics);
        Assert.Null(entry.DurationSeconds);
    }

    [Fact]
    public async Task FetchLyricsAsync_CarriesTheMatchedEntrysDurationForTheTimingCheck()
    {
        var handler = new RoutingHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/get")
            ? Json(Entry(9, 174.5, "[00:01.00] ours"))
            : Json("[]"));

        var result = await CreateService(handler).FetchLyricsAsync(Song("RUBBERZ", "Fenix Flexin", 174));

        Assert.Equal(174.5, result!.DurationSeconds);
    }

    private static SongMetadata Song(string title, string artist, int durationSeconds) => new()
    {
        SourcePath = $"/s/{title}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1_000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = title,
        Artist = artist,
        DurationSeconds = durationSeconds,
    };

    [Fact]
    public async Task GetEntryAsync_AnEntryLrclibNoLongerHasIsNull()
        => Assert.Null(await CreateService(new RoutingHandler(_ => NotFound())).GetEntryAsync(1));

    [Fact]
    public async Task GetEntryAsync_ARateLimitSaysHowLongToWait()
    {
        var delta = new RoutingHandler(_ => RateLimited(r => r.Headers.RetryAfter = new(TimeSpan.FromSeconds(7))));
        var date = new RoutingHandler(_ => RateLimited(r => r.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddSeconds(90))));
        var none = new RoutingHandler(_ => RateLimited(_ => { }));

        var byDelta = await Assert.ThrowsAsync<LrcLibRateLimitedException>(() => CreateService(delta).GetEntryAsync(1));
        var byDate = await Assert.ThrowsAsync<LrcLibRateLimitedException>(() => CreateService(date).GetEntryAsync(1));
        var unsaid = await Assert.ThrowsAsync<LrcLibRateLimitedException>(() => CreateService(none).GetEntryAsync(1));

        Assert.Equal(TimeSpan.FromSeconds(7), byDelta.RetryAfter);
        Assert.InRange(byDate.RetryAfter!.Value, TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
        Assert.Null(unsaid.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "<html><body>Bad gateway</body></html>")]
    [InlineData(HttpStatusCode.OK, "{\"id\": \"not a number\"}")]
    [InlineData(HttpStatusCode.OK, "null")]
    [InlineData(HttpStatusCode.OK, "{\"id\": 999, \"syncedLyrics\": \"[00:01.00] someone else's\"}")]
    public async Task GetEntryAsync_AnAnswerThatIsNotTheEntryIsAnHttpError(HttpStatusCode status, string body)
    {
        var handler = new RoutingHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, body.StartsWith('<') ? "text/html" : "application/json"),
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(handler).GetEntryAsync(36178369));
    }

    private static HttpResponseMessage RateLimited(Action<HttpResponseMessage> headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        headers(response);
        return response;
    }

    private static LrcLibService CreateService(RoutingHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://lrclib.net/") };
        return new LrcLibService(httpClient, NullLogger<LrcLibService>.Instance);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(route(request));
    }
}
