using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Enrichment.Providers;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public sealed class MusicBrainzAlbumIndexTests
{
    [Fact]
    public async Task AlbumTracks_ShareSingleReleaseLookupAcrossRemainingTracks_WhileLooseSinglePaysZeroExtraCalls()
    {
        var releaseRecordings = new List<MusicBrainzRecording>
        {
            Rec("rec-1", "Track One", "Artist", "rel-1", "Great Album", 200_000),
            Rec("rec-2", "Track Two", "Artist", "rel-1", "Great Album", 210_000),
            Rec("rec-3", "Track Three", "Artist", "rel-1", "Great Album", 190_000),
            Rec("rec-4", "Track Four", "Artist", "rel-1", "Great Album", 205_000),
        };
        var svc = new StubMbService
        {
            Search = (_, title, _) =>
            [
                releaseRecordings.Single(r => r.Title == title),
            ],
            ReleaseRecordings = _ => releaseRecordings,
        };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var index = new MusicBrainzAlbumIndex(svc, cache, NullLogger<MusicBrainzAlbumIndex>.Instance);
        var provider = CreateProvider(svc, index);

        // Track 1: normal recording search; notes rel-1 without triggering a release lookup yet.
        var o1 = await provider.TryEnrichAsync(Song("Artist", "Great Album", "Track One", 200));
        Assert.IsType<ProviderMatched>(o1);
        Assert.Equal(1, svc.SearchCalls);
        Assert.Equal(0, svc.ReleaseRecordingCalls);

        // Track 2: loads rel-1 once via LookupReleaseRecordingsAsync and matches locally (no SearchAsync).
        var o2 = await provider.TryEnrichAsync(Song("Artist", "Great Album", "Track Two", 210));
        var m2 = Assert.IsType<ProviderMatched>(o2);
        Assert.Equal("rec-2", m2.Result.MusicBrainzId);
        Assert.Equal(1, svc.SearchCalls);
        Assert.Equal(1, svc.ReleaseRecordingCalls);

        // Tracks 3 and 4: zero MusicBrainz calls of any kind.
        var o3 = await provider.TryEnrichAsync(Song("Artist", "Great Album", "Track Three", 190));
        var o4 = await provider.TryEnrichAsync(Song("Artist", "Great Album", "Track Four", 205));
        Assert.Equal("rec-3", Assert.IsType<ProviderMatched>(o3).Result.MusicBrainzId);
        Assert.Equal("rec-4", Assert.IsType<ProviderMatched>(o4).Result.MusicBrainzId);
        Assert.Equal(1, svc.SearchCalls);
        Assert.Equal(1, svc.ReleaseRecordingCalls);
    }

    [Fact]
    public async Task BonusTrackNotOnCachedRelease_FallsBackToRecordingSearch()
    {
        var svc = new StubMbService
        {
            Search = (_, title, _) => title == "Bonus Track"
                ? [Rec("rec-bonus", "Bonus Track", "Artist", "rel-deluxe", "Great Album", 230_000)]
                : [Rec("rec-1", "Track One", "Artist", "rel-1", "Great Album", 200_000)],
            ReleaseRecordings = _ =>
            [
                Rec("rec-1", "Track One", "Artist", "rel-1", "Great Album", 200_000),
            ],
        };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var index = new MusicBrainzAlbumIndex(svc, cache, NullLogger<MusicBrainzAlbumIndex>.Instance);
        var provider = CreateProvider(svc, index);

        Assert.IsType<ProviderMatched>(await provider.TryEnrichAsync(Song("Artist", "Great Album", "Track One", 200)));

        var bonus = await provider.TryEnrichAsync(Song("Artist", "Great Album", "Bonus Track", 230));
        var matched = Assert.IsType<ProviderMatched>(bonus);
        Assert.Equal("rec-bonus", matched.Result.MusicBrainzId);
        Assert.Equal(2, svc.SearchCalls);
        Assert.Equal(1, svc.ReleaseRecordingCalls);
    }

    [Fact]
    public async Task RateLimitAndTransientFailure_AreNeverCached()
    {
        var attempt = 0;
        var svc = new StubMbService
        {
            ReleaseRecordings = _ =>
            {
                attempt++;
                if (attempt == 1)
                    throw new ProviderRateLimitedException(TimeSpan.FromSeconds(2));
                if (attempt == 2)
                    return null;
                return [Rec("rec-2", "Track Two", "Artist", "rel-1", "Album", 200_000)];
            },
        };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var index = new MusicBrainzAlbumIndex(svc, cache, NullLogger<MusicBrainzAlbumIndex>.Instance);
        index.NoteAlbumRelease("Artist", "Album", "rel-1");

        await Assert.ThrowsAsync<ProviderRateLimitedException>(() => index.GetRecordingsAsync("Artist", "Album"));
        Assert.Empty(await index.GetRecordingsAsync("Artist", "Album"));
        var third = await index.GetRecordingsAsync("Artist", "Album");
        Assert.Single(third);
        Assert.Equal(3, svc.ReleaseRecordingCalls);

        // Now cached: 4th call makes no HTTP call.
        Assert.Single(await index.GetRecordingsAsync("Artist", "Album"));
        Assert.Equal(3, svc.ReleaseRecordingCalls);
    }

    [Fact]
    public async Task ConcurrentSiblingLookups_SingleFlightIntoOneReleaseRequest()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<MusicBrainzRecording>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = new StubMbService
        {
            ReleaseRecordingsAsync = (_, _) => gate.Task,
        };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var index = new MusicBrainzAlbumIndex(svc, cache, NullLogger<MusicBrainzAlbumIndex>.Instance);
        index.NoteAlbumRelease("Artist", "Album", "rel-1");

        var t1 = index.GetRecordingsAsync("Artist", "Album");
        var t2 = index.GetRecordingsAsync("Artist", "Album");
        gate.SetResult([Rec("rec-1", "Track One", "Artist", "rel-1", "Album", 200_000)]);

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(1, svc.ReleaseRecordingCalls);
        Assert.Single(results[0]);
        Assert.Single(results[1]);
    }

    [Fact]
    public async Task CancelledCaller_DoesNotLeakInFlightEntryOrReplayStaleFault()
    {
        var firstGate = new TaskCompletionSource<IReadOnlyList<MusicBrainzRecording>?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        var svc = new StubMbService
        {
            ReleaseRecordingsAsync = (_, _) =>
            {
                call++;
                return call == 1
                    ? firstGate.Task
                    : Task.FromResult<IReadOnlyList<MusicBrainzRecording>?>(
                        [Rec("rec-1", "Track One", "Artist", "rel-1", "Album", 200_000)]);
            },
        };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var index = new MusicBrainzAlbumIndex(svc, cache, NullLogger<MusicBrainzAlbumIndex>.Instance);
        index.NoteAlbumRelease("Artist", "Album", "rel-1");

        using var cts = new CancellationTokenSource();
        var cancelledTask = index.GetRecordingsAsync("Artist", "Album", cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);

        // The abandoned first fetch later faults with a rate limit; _inFlight must still be cleaned up
        // so the next caller retries cleanly rather than replaying the stale fault.
        var siblingTask = index.GetRecordingsAsync("Artist", "Album");
        firstGate.SetException(new ProviderRateLimitedException(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAsync<ProviderRateLimitedException>(() => siblingTask);

        var retry = await index.GetRecordingsAsync("Artist", "Album");
        Assert.Single(retry);
        Assert.Equal(2, svc.ReleaseRecordingCalls);
    }

    [Fact]
    public async Task AlbumMismatchAndPathGuessedAlbum_AreNeverPinnedInAlbumIndex()
    {
        var svc = new StubMbService
        {
            Search = (_, title, _) =>
            [
                // Returns a Greatest Hits compilation rather than the tagged album.
                Rec("rec-gh", title, "Artist", "rel-greatest-hits", "Greatest Hits", 200_000),
            ],
            ReleaseRecordings = _ =>
            [
                Rec("rec-gh", "Track Two", "Artist", "rel-greatest-hits", "Greatest Hits", 200_000),
            ],
        };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var index = new MusicBrainzAlbumIndex(svc, cache, NullLogger<MusicBrainzAlbumIndex>.Instance);
        var provider = CreateProvider(svc, index);

        // Track 1 has album_mismatch ("Greatest Hits" vs "Studio Album"): must not pin rel-greatest-hits.
        await provider.TryEnrichAsync(Song("Artist", "Studio Album", "Track One", 200));
        await provider.TryEnrichAsync(Song("Artist", "Studio Album", "Track Two", 200));
        Assert.Equal(0, svc.ReleaseRecordingCalls);
        Assert.Equal(2, svc.SearchCalls);

        // File with embedded Artist+Title tags but blank Album sitting under /source/Artist/Downloads/:
        // AlbumFromPath is true, so "Downloads" must never pin or query the album index.
        var pathAlbumSong1 = Song("Artist", "", "Loose One", 200);
        pathAlbumSong1.Album = null;
        pathAlbumSong1.SourcePath = "/source/Artist/Downloads/01 - Loose One.flac";
        var pathAlbumSong2 = Song("Artist", "", "Loose Two", 200);
        pathAlbumSong2.Album = null;
        pathAlbumSong2.SourcePath = "/source/Artist/Downloads/02 - Loose Two.flac";

        await provider.TryEnrichAsync(pathAlbumSong1);
        await provider.TryEnrichAsync(pathAlbumSong2);
        Assert.Equal(0, svc.ReleaseRecordingCalls);
        Assert.Equal(4, svc.SearchCalls);
    }

    [Fact]
    public async Task LookupReleaseRecordingsAsync_MapsReleaseGroupLabelIsrcAndArtistCredits()
    {
        const string json = """
            {
              "id": "rel-99",
              "title": "Test Release",
              "date": "2021-05-14",
              "barcode": "0123456789012",
              "label-info": [{ "catalog-number": "CAT-01", "label": { "name": "Test Label" } }],
              "release-group": {
                "id": "rg-99",
                "primary-type": "Album",
                "secondary-types": ["Compilation"],
                "first-release-date": "2020-01-01"
              },
              "artist-credit": [{ "name": "Release Artist", "artist": { "id": "art-rel", "name": "Release Artist", "sort-name": "Artist, Release" } }],
              "media": [{
                "position": 1,
                "track-count": 1,
                "tracks": [{
                  "position": 1,
                  "title": "Track Title",
                  "length": 205000,
                  "recording": {
                    "id": "rec-99",
                    "title": "Track Title",
                    "length": 205000,
                    "isrcs": ["USABC2100001"],
                    "genres": [{ "name": "electronic", "count": 5 }],
                    "artist-credit": [
                      { "name": "Alice", "joinphrase": " & ", "artist": { "id": "a1", "name": "Alice", "sort-name": "Alice" } },
                      { "name": "Bob", "artist": { "id": "a2", "name": "Bob", "sort-name": "Bob" } }
                    ]
                  }
                }]
              }]
            }
            """;

        var handler = new FakeJsonHandler(json);
        var service = new MusicBrainzWebService(
            new HttpClient(handler) { BaseAddress = new Uri("https://musicbrainz.example.test/ws/2/") },
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions { MusicBrainzRequestsPerSecond = 1000 }),
            NullLogger<MusicBrainzWebService>.Instance);

        var recordings = await service.LookupReleaseRecordingsAsync("rel-99");

        Assert.NotNull(recordings);
        var rec = Assert.Single(recordings);
        Assert.Equal("rec-99", rec.Id);
        Assert.Equal("Track Title", rec.Title);
        Assert.Equal("Alice & Bob", rec.Artist);
        Assert.Equal("Alice", rec.AlbumArtist);
        Assert.Equal("Alice; Bob", rec.Artists);
        Assert.Equal("a1; a2", rec.ArtistMusicBrainzIds);
        Assert.Equal("a1", rec.AlbumArtistMusicBrainzId);
        Assert.Equal("rel-99", rec.ReleaseId);
        Assert.Equal("rg-99", rec.ReleaseGroupId);
        Assert.Equal("album", rec.ReleaseTypePrimary);
        Assert.Equal("album; compilation", rec.ReleaseTypes);
        Assert.True(rec.IsCompilation);
        Assert.Equal(2021, rec.Year);
        Assert.Equal("2021-05-14", rec.ReleaseDate);
        Assert.Equal("2020-01-01", rec.OriginalReleaseDate);
        Assert.Equal("USABC2100001", rec.Isrc);
        Assert.Equal("Electronic", rec.Genre);
        Assert.Equal("Test Label", rec.Label);
        Assert.Equal("CAT-01", rec.CatalogNumber);
        Assert.Equal("0123456789012", rec.Barcode);
        Assert.Equal(1, rec.TotalDiscs);
        Assert.Equal(1, rec.TotalTracks);
    }

    private static MusicBrainzWebEnrichmentProvider CreateProvider(IMusicBrainzWebService svc, MusicBrainzAlbumIndex index) =>
        new(svc, new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions()), NullLogger<MusicBrainzWebEnrichmentProvider>.Instance, index);

    private static MusicBrainzRecording Rec(string id, string title, string artist, string releaseId, string album, int lengthMs) =>
        new(id, title, artist, artist, releaseId, album, 2020, null, lengthMs, Score: 100);

    private static SongMetadata Song(string artist, string album, string title, int durationSeconds) => new()
    {
        SourcePath = $"/source/{artist}/{album}/{title}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Artist = artist,
        AlbumArtist = artist,
        Album = album,
        Title = title,
        DurationSeconds = durationSeconds,
    };

    private sealed class StubMbService : IMusicBrainzWebService
    {
        public Func<string, string, string?, IReadOnlyList<MusicBrainzRecording>>? Search { get; init; }
        public Func<string, IReadOnlyList<MusicBrainzRecording>?>? ReleaseRecordings { get; init; }
        public Func<string, CancellationToken, Task<IReadOnlyList<MusicBrainzRecording>?>>? ReleaseRecordingsAsync { get; init; }
        public int SearchCalls { get; private set; }
        public int ReleaseRecordingCalls { get; private set; }

        public Task<MusicBrainzRecording?> LookupByRecordingIdAsync(string mbid, CancellationToken ct = default) =>
            Task.FromResult<MusicBrainzRecording?>(null);

        public Task<MusicBrainzRecording?> LookupByIsrcAsync(string isrc, CancellationToken ct = default) =>
            Task.FromResult<MusicBrainzRecording?>(null);

        public Task<IReadOnlyList<MusicBrainzRecording>> SearchAsync(
            string artist, string title, int limit, string? album = null, CancellationToken ct = default)
        {
            SearchCalls++;
            return Task.FromResult(Search?.Invoke(artist, title, album) ?? []);
        }

        public Task<IReadOnlyList<MusicBrainzRecording>> SearchFreeTextAsync(string query, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MusicBrainzRecording>>([]);

        public Task<MusicBrainzRelease?> LookupReleaseAsync(string releaseId, CancellationToken ct = default) =>
            Task.FromResult<MusicBrainzRelease?>(null);

        public Task<IReadOnlyList<MusicBrainzRecording>?> LookupReleaseRecordingsAsync(string releaseId, CancellationToken ct = default)
        {
            ReleaseRecordingCalls++;
            if (ReleaseRecordingsAsync is not null)
                return ReleaseRecordingsAsync(releaseId, ct);
            return Task.FromResult(ReleaseRecordings?.Invoke(releaseId));
        }

        public Task<IReadOnlyList<MusicBrainzReleaseSearchResult>> SearchReleasesAsync(
            string artist, string album, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MusicBrainzReleaseSearchResult>>([]);
    }

    private sealed class FakeJsonHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }
}
