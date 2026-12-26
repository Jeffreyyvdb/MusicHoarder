using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.RateLimiting;
using MusicHoarder.Api.Tests.Playback;

namespace MusicHoarder.Api.Tests.Enrichment;

public class AppleMusicLyricsServiceTests
{
    private const string SyncedBody = """
        {"type":"Syllable","content":[],"elrc":"x","elrcMultiPerson":"x","metadata":{},"ttmlContent":"<tt/>",
         "lrc":"[by:Generated using Lyrically API]\n[00:00.000]First invented line\n[00:03.725]Second invented line\n[00:07.126]Third invented line",
         "plain":"[Verse]\nFirst invented line\nSecond invented line\n\n[Chorus]\nThird invented line"}
        """;

    private const string UnsyncedBody = """
        {"type":"None","content":[],"lrc":null,"plain":"[Verse]\nOnly invented words\nStill invented"}
        """;

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubCatalog(Func<string, IReadOnlyList<AppleMusicCatalogTrack>> search) : IAppleMusicCatalogService
    {
        public List<string> Queries { get; } = [];

        public Task<IReadOnlyList<AppleMusicCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default)
        {
            Queries.Add(query);
            return Task.FromResult(search(query));
        }

        public Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AppleAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AppleAlbumDetail?> GetAlbumAsync(string collectionId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static AppleMusicCatalogTrack Hit(
        string id = "555", string title = "Invented Song", string artist = "Invented Artist", int durationMs = 200_000) =>
        new(id, title, artist, "Invented Album", 2020, 1, durationMs, null);

    private static AppleMusicLyricsService Create(Handler handler, StubCatalog catalog, TimeProvider? clock = null) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://lyrics.example.test/") },
        catalog,
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { AppleMusicLyricsRequestsPerSecond = 1000 }),
        NullLogger<AppleMusicLyricsService>.Instance,
        clock ?? new ManualTimeProvider(Start));

    private static StubCatalog OneHit() => new(_ => [Hit()]);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static SongMetadata Song(int? durationSeconds = 200) => new()
    {
        SourcePath = "/src/a.flac",
        FileName = "a.flac",
        Extension = ".flac",
        FileSizeBytes = 1L,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = "Invented Artist",
        Title = "Invented Song",
        DurationSeconds = durationSeconds,
    };

    [Fact]
    public async Task SyncedAnswer_GivesTimedLinesWithoutTagLinesAndPlainWithoutSectionHeaders()
    {
        var handler = new Handler(_ => Json(SyncedBody));

        var result = await Create(handler, OneHit()).FetchLyricsAsync(Song());

        Assert.NotNull(result);
        Assert.Equal(
            "[00:00.000]First invented line\n[00:03.725]Second invented line\n[00:07.126]Third invented line",
            result.SyncedLyrics);
        Assert.Equal("First invented line\nSecond invented line\n\nThird invented line", result.PlainLyrics);
        Assert.False(result.IsInstrumental);
        Assert.Equal(LyricsOrigin.AppleMusic, result.Origin);
        Assert.Equal(200.0, result.DurationSeconds);
        Assert.Equal("/apple-music/lyrics?id=555", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task UnsyncedAnswer_GivesPlainOnly()
    {
        var result = await Create(new Handler(_ => Json(UnsyncedBody)), OneHit()).FetchLyricsAsync(Song());

        Assert.NotNull(result);
        Assert.Null(result.SyncedLyrics);
        Assert.Equal("Only invented words\nStill invented", result.PlainLyrics);
    }

    [Fact]
    public async Task SyncedWithoutPlain_DerivesPlainFromTheTimedLines()
    {
        var body = """{"type":"Line","lrc":"[00:01.00]One\n[00:02.00]Two","plain":null}""";

        var result = await Create(new Handler(_ => Json(body)), OneHit()).FetchLyricsAsync(Song());

        Assert.Equal("One\nTwo", result!.PlainLyrics);
    }

    [Fact]
    public async Task AnswerWithNoWords_IsNull()
    {
        var body = """{"type":"None","lrc":null,"plain":"[Verse]\n"}""";

        Assert.Null(await Create(new Handler(_ => Json(body)), OneHit()).FetchLyricsAsync(Song()));
    }

    [Fact]
    public async Task HtmlInsteadOfJson_IsNull()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>Bad gateway</html>", System.Text.Encoding.UTF8, "text/html"),
        });

        Assert.Null(await Create(handler, OneHit()).FetchLyricsAsync(Song()));
    }

    [Fact]
    public async Task NoConfidentHit_IsNullAndPaxsenixIsNeverAsked()
    {
        var catalog = new StubCatalog(_ => [Hit(title: "A Different Song"), Hit(artist: "Someone Else")]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(Song()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task HitWhoseLengthDisagrees_IsNotUsed()
    {
        var catalog = new StubCatalog(_ => [Hit(durationMs: 260_000)]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(Song(durationSeconds: 200)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SongWithoutLength_AcceptsTheFirstMatchingHit()
    {
        var catalog = new StubCatalog(_ => [Hit(id: "1", durationMs: 90_000), Hit(id: "2")]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.NotNull(await Create(handler, catalog).FetchLyricsAsync(Song(durationSeconds: null)));
        Assert.Equal("/apple-music/lyrics?id=1", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task SeveralConfidentHits_TakesTheClosestInLength()
    {
        var catalog = new StubCatalog(_ => [Hit(id: "1", durationMs: 203_000), Hit(id: "2", durationMs: 200_500)]);
        var handler = new Handler(_ => Json(SyncedBody));

        await Create(handler, catalog).FetchLyricsAsync(Song());

        Assert.Equal("/apple-music/lyrics?id=2", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task ATitleEqualToOurs_WinsOverACloserBracketedVersion()
    {
        var catalog = new StubCatalog(_ =>
        [
            Hit(id: "1", title: "Invented Song (Mandarin Version) [feat. Someone]", durationMs: 200_050),
            Hit(id: "2", durationMs: 200_400),
        ]);
        var handler = new Handler(_ => Json(SyncedBody));

        await Create(handler, catalog).FetchLyricsAsync(Song());

        Assert.Equal("/apple-music/lyrics?id=2", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task AHitCreditingMoreArtists_StillMatchesOurPrimaryArtist()
    {
        var catalog = new StubCatalog(_ =>
        [
            Hit(id: "1", title: "Invented Song (Other Language Version)", durationMs: 200_050),
            Hit(id: "2", artist: "Invented Artist & Guest Artist", durationMs: 200_400),
        ]);
        var handler = new Handler(_ => Json(SyncedBody));

        await Create(handler, catalog).FetchLyricsAsync(Song());

        Assert.Equal("/apple-music/lyrics?id=2", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task OnlyAnotherLanguageVersion_IsNotUsed()
    {
        var catalog = new StubCatalog(_ => [Hit(title: "Invented Song (Mandarin Version)")]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(Song()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ARemasteredCopy_IsUsed()
    {
        var catalog = new StubCatalog(_ => [Hit(title: "Invented Song (2011 Remaster)")]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.NotNull(await Create(handler, catalog).FetchLyricsAsync(Song()));
    }

    [Fact]
    public async Task RemasteredOwnTitle_AcceptsPlainStudioCopy()
    {
        var song = Song();
        song.Title = "Invented Song (2019 Remaster)";
        var catalog = new StubCatalog(_ => [Hit(title: "Invented Song")]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.NotNull(await Create(handler, catalog).FetchLyricsAsync(song));
    }

    [Fact]
    public async Task RemasteredOwnTitle_StillRejectsAnotherLanguageVersion()
    {
        var song = Song();
        song.Title = "Invented Song (2019 Remaster)";
        var catalog = new StubCatalog(_ => [Hit(title: "Invented Song (Mandarin Version)")]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(song));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("Invented Song (Mandarin Version - Radio Edit)")]
    [InlineData("Invented Song (Mandarin Version) (2011 Remaster)")]
    public async Task CombinedLanguageAndEditionMarker_IsNotUsed(string hitTitle)
    {
        var catalog = new StubCatalog(_ => [Hit(title: hitTitle)]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(Song()));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("Don't Stop Believin'", "Don't Stop Believing")]
    [InlineData("Semi-Charmed Life", "Semi Charmed Life")]
    public async Task MinorTitleSpellingOrHyphenDifference_WithoutExtraBrackets_IsUsed(string ourTitle, string hitTitle)
    {
        var song = Song();
        song.Title = ourTitle;
        var catalog = new StubCatalog(_ => [Hit(title: hitTitle)]);
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.NotNull(await Create(handler, catalog).FetchLyricsAsync(song));
    }

    [Fact]
    public async Task ConfirmedDurationHit_OutranksUnknownDurationHit()
    {
        var catalog = new StubCatalog(_ =>
        [
            Hit(id: "unknown", durationMs: 0),
            Hit(id: "confirmed", durationMs: 200_100),
        ]);
        var handler = new Handler(_ => Json(SyncedBody));

        await Create(handler, catalog).FetchLyricsAsync(Song(durationSeconds: 200));

        Assert.Equal("/apple-music/lyrics?id=confirmed", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task PlainCopy_ChecksRemainingCopiesForSyncedLyrics()
    {
        var catalog = new StubCatalog(_ => [Hit(id: "1"), Hit(id: "2", durationMs: 201_000)]);
        var handler = new Handler(r => r.RequestUri!.Query.Contains("id=1")
            ? Json(UnsyncedBody)
            : Json(SyncedBody));

        var result = await Create(handler, catalog).FetchLyricsAsync(Song());

        Assert.NotNull(result?.SyncedLyrics);
        Assert.Equal(["/apple-music/lyrics?id=1", "/apple-music/lyrics?id=2"], handler.Requests);
    }

    [Fact]
    public async Task PlainCopy_IsReturnedWhenLaterCopyFails()
    {
        var catalog = new StubCatalog(_ => [Hit(id: "1"), Hit(id: "2", durationMs: 201_000)]);
        var handler = new Handler(r => r.RequestUri!.Query.Contains("id=1")
            ? Json(UnsyncedBody)
            : new HttpResponseMessage(HttpStatusCode.BadGateway));

        var result = await Create(handler, catalog).FetchLyricsAsync(Song());

        Assert.NotNull(result);
        Assert.Null(result.SyncedLyrics);
        Assert.Equal("Only invented words\nStill invented", result.PlainLyrics);
    }

    [Fact]
    public async Task NotFoundForOneCopy_TriesTheNextCopy()
    {
        var catalog = new StubCatalog(_ => [Hit(id: "1"), Hit(id: "2", durationMs: 201_000)]);
        var handler = new Handler(r => r.RequestUri!.Query.Contains("id=1")
            ? Json("""{"error":true,"message":"Track not found"}""", HttpStatusCode.NotFound)
            : Json(SyncedBody));

        var result = await Create(handler, catalog).FetchLyricsAsync(Song());

        Assert.NotNull(result?.SyncedLyrics);
        Assert.Equal(["/apple-music/lyrics?id=1", "/apple-music/lyrics?id=2"], handler.Requests);
    }

    [Fact]
    public async Task AFailure_DoesNotTryOtherCopies()
    {
        var catalog = new StubCatalog(_ => [Hit(id: "1"), Hit(id: "2")]);
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(Song()));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RateLimitedItunesSearch_IsNull()
    {
        var catalog = new StubCatalog(_ => throw new ProviderRateLimitedException(TimeSpan.FromSeconds(30)));
        var handler = new Handler(_ => Json(SyncedBody));

        Assert.Null(await Create(handler, catalog).FetchLyricsAsync(Song()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ARunOfFailures_StopsAskingUntilTheCooldownPasses()
    {
        var clock = new ManualTimeProvider(Start);
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var service = Create(handler, OneHit(), clock);

        for (var i = 0; i < 5; i++)
            await service.FetchLyricsAsync(Song());
        Assert.Equal(5, handler.Requests.Count);

        await service.FetchLyricsAsync(Song());
        Assert.Equal(5, handler.Requests.Count);

        clock.Advance(TimeSpan.FromMinutes(11));
        await service.FetchLyricsAsync(Song());
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task NotFounds_NeverCountAsFailures()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = Create(handler, OneHit());

        for (var i = 0; i < 12; i++)
            await service.FetchLyricsAsync(Song());

        Assert.Equal(12, handler.Requests.Count);
    }

    [Fact]
    public async Task SongWithoutTitleOrArtist_AsksNobody()
    {
        var catalog = OneHit();
        var song = Song();
        song.Title = null;

        Assert.Null(await Create(new Handler(_ => Json(SyncedBody)), catalog).FetchLyricsAsync(song));
        Assert.Empty(catalog.Queries);
    }

    [Fact]
    public async Task Cancellation_RethrowsWithoutTrippingBackoff()
    {
        CancellationTokenSource? activeCts = null;
        var handler = new Handler(_ =>
        {
            if (activeCts is not null)
            {
                activeCts.Cancel();
                throw new OperationCanceledException(activeCts.Token);
            }

            return Json(SyncedBody);
        });
        var service = Create(handler, OneHit());

        for (var i = 0; i < 6; i++)
        {
            using var cts = new CancellationTokenSource();
            activeCts = cts;
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.FetchLyricsAsync(Song(), cts.Token));
        }

        activeCts = null;
        Assert.NotNull(await service.FetchLyricsAsync(Song()));
    }

    [Fact]
    public void Backoff_DoublesUpToSixHours_ResetsOnAnswer_AndIgnoresFailuresWhileClosed()
    {
        var backoff = new ExponentialCooldownGate(
            failuresToTrip: 5,
            firstCooldown: TimeSpan.FromMinutes(10),
            maxCooldown: TimeSpan.FromHours(6),
            resetCounterOnTrip: true);
        var now = Start;

        // First trip: 10 minutes.
        for (var i = 0; i < 4; i++)
            Assert.Null(backoff.Failed(now));
        Assert.Equal(now + TimeSpan.FromMinutes(10), backoff.Failed(now)?.Until);
        Assert.True(backoff.IsClosed(now + TimeSpan.FromMinutes(9)));

        // Late in-flight failures arriving while the gate is already closed must not pre-charge the next run.
        for (var i = 0; i < 4; i++)
            Assert.Null(backoff.Failed(now + TimeSpan.FromSeconds(1)));

        // After cooldown expires, a full 5 failures are required to trip the doubled 20-minute cooldown.
        now += TimeSpan.FromMinutes(11);
        Assert.False(backoff.IsClosed(now));
        for (var i = 0; i < 4; i++)
            Assert.Null(backoff.Failed(now));
        Assert.Equal(now + TimeSpan.FromMinutes(20), backoff.Failed(now)?.Until);

        // Subsequent trips double until capped at 6 hours (40m, 80m, 160m, 320m, 360m).
        var expectedMinutes = new[] { 40, 80, 160, 320, 360, 360 };
        foreach (var minutes in expectedMinutes)
        {
            now += TimeSpan.FromHours(7);
            for (var i = 0; i < 4; i++)
                Assert.Null(backoff.Failed(now));
            Assert.Equal(now + TimeSpan.FromMinutes(minutes), backoff.Failed(now)?.Until);
        }

        // Any answer resets both the failure run and the cooldown back to 10 minutes.
        now += TimeSpan.FromHours(7);
        backoff.Answered();
        for (var i = 0; i < 4; i++)
            Assert.Null(backoff.Failed(now));
        Assert.Equal(now + TimeSpan.FromMinutes(10), backoff.Failed(now)?.Until);
    }

    [Fact]
    public async Task AlbumIndex_ReusesCachedAlbumTracklistWithoutCallingPerTrackSearch()
    {
        var handler = new Handler(_ => Json(SyncedBody));
        var albumCatalog = new AlbumStubCatalog(
            candidates: [new AppleAlbumCandidate("col-1", "Invented Album", "Invented Artist")],
            detail: new AppleAlbumDetail("col-1", "Invented Album", "Invented Artist", 2020, null,
            [
                new AppleAlbumTrackItem(1, 1, "Invented Song", 200_000, "101", "Invented Artist"),
                new AppleAlbumTrackItem(1, 2, "Second Song", 180_000, "102", "Invented Artist & Guest"),
            ]));
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            AppleMusicLyricsRequestsPerSecond = 1000,
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var albumIndex = new AppleMusicAlbumIndex(albumCatalog, cache, opts, NullLogger<AppleMusicAlbumIndex>.Instance);
        var service = new AppleMusicLyricsService(
            new HttpClient(handler) { BaseAddress = new Uri("https://lyrics.example.test/") },
            albumCatalog,
            opts,
            NullLogger<AppleMusicLyricsService>.Instance,
            new ManualTimeProvider(Start),
            albumIndex);

        var track1 = Song(200);
        track1.Album = "Invented Album";
        track1.AlbumArtist = "Invented Artist";

        var track2 = Song(180);
        track2.Title = "Second Song";
        track2.Artist = "Invented Artist feat. Guest";
        track2.Album = "Invented Album";
        track2.AlbumArtist = "Invented Artist";

        var r1 = await service.FetchLyricsAsync(track1);
        var r2 = await service.FetchLyricsAsync(track2);

        Assert.NotNull(r1);
        Assert.NotNull(r2);
        Assert.Empty(albumCatalog.TrackSearchQueries);
        Assert.Equal(1, albumCatalog.AlbumSearchCalls);
        Assert.Equal(1, albumCatalog.AlbumLookupCalls);
        Assert.Equal(["/apple-music/lyrics?id=101", "/apple-music/lyrics?id=102"], handler.Requests);
    }

    [Fact]
    public async Task AlbumIndex_BonusTrackMissingFromAlbum_FallsBackToTrackSearch()
    {
        var handler = new Handler(_ => Json(SyncedBody));
        var albumCatalog = new AlbumStubCatalog(
            candidates: [new AppleAlbumCandidate("col-1", "Invented Album", "Invented Artist")],
            detail: new AppleAlbumDetail("col-1", "Invented Album", "Invented Artist", 2020, null,
            [
                new AppleAlbumTrackItem(1, 1, "Other Track", 200_000, "101", "Invented Artist"),
            ]),
            trackSearch: _ => [Hit(id: "999", title: "Bonus Track", artist: "Invented Artist", durationMs: 210_000)]);
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            AppleMusicLyricsRequestsPerSecond = 1000,
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var albumIndex = new AppleMusicAlbumIndex(albumCatalog, cache, opts, NullLogger<AppleMusicAlbumIndex>.Instance);
        var service = new AppleMusicLyricsService(
            new HttpClient(handler) { BaseAddress = new Uri("https://lyrics.example.test/") },
            albumCatalog,
            opts,
            NullLogger<AppleMusicLyricsService>.Instance,
            new ManualTimeProvider(Start),
            albumIndex);

        var bonus = Song(210);
        bonus.Title = "Bonus Track";
        bonus.Album = "Invented Album";
        bonus.AlbumArtist = "Invented Artist";

        var result = await service.FetchLyricsAsync(bonus);

        Assert.NotNull(result);
        Assert.Single(albumCatalog.TrackSearchQueries);
        Assert.Equal(["/apple-music/lyrics?id=999"], handler.Requests);
    }

    private sealed class AlbumStubCatalog(
        IReadOnlyList<AppleAlbumCandidate> candidates,
        AppleAlbumDetail? detail,
        Func<string, IReadOnlyList<AppleMusicCatalogTrack>>? trackSearch = null) : IAppleMusicCatalogService
    {
        public List<string> TrackSearchQueries { get; } = [];
        public int AlbumSearchCalls { get; private set; }
        public int AlbumLookupCalls { get; private set; }

        public Task<IReadOnlyList<AppleMusicCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default)
        {
            TrackSearchQueries.Add(query);
            return Task.FromResult(trackSearch?.Invoke(query) ?? []);
        }

        public Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AppleAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default)
        {
            AlbumSearchCalls++;
            return Task.FromResult(candidates);
        }

        public Task<AppleAlbumDetail?> GetAlbumAsync(string collectionId, CancellationToken ct = default)
        {
            AlbumLookupCalls++;
            return Task.FromResult(detail);
        }
    }
}
