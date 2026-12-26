using MusicHoarder.Api.Tests.Spotify;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Discover;

public class SpotifyPlaylistArchiveClientTests
{
    private const string Old = "https://example.test/old";
    private const string New = "https://example.test/new";
    private const string IdA = "37i9dQZF1DXcBWIGoYBM5M";
    private const string IdB = "37i9dQZF1DX0XUsuxWHRQd";

    private static byte[] Brotli(string json)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            brotli.Write(Encoding.UTF8.GetBytes(json));
        return output.ToArray();
    }

    private static HttpResponseMessage MetadataResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Brotli(json)) };

    private static string Metadata(params (string Id, string Name, long Followers)[] entries) =>
        "{" + string.Join(",", entries.Select(e =>
            $$"""
            "{{e.Id}}": { "description": "", "num_followers": {{e.Followers}}, "original_name": "{{e.Name}}", "owner": { "name": "Spotify" }, "snapshot_id": "snap", "unique_name": "{{e.Name}}" }
            """)) + "}";

    private static string TracksFile(string title) =>
        $$"""{ "tracks": [ { "added_at": "2026-11-06 05:02:41", "artists": [ { "name": "Ann" } ], "duration_ms": 1000, "name": "{{title}}", "url": "https://open.spotify.com/track/3h5T5JypYU7huFiVYhv1dr" } ] }""";

    private sealed class Stub : HttpMessageHandler
    {
        private readonly Lock requestsLock = new();
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> AsyncRoutes { get; } = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];

        public Stub Metadata(string baseUrl, string json)
        {
            Routes[$"{baseUrl}/playlists/metadata/metadata-full.json.br"] = () => MetadataResponse(json);
            return this;
        }

        public Stub FailMetadata(string baseUrl)
        {
            Routes[$"{baseUrl}/playlists/metadata/metadata-full.json.br"] =
                () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return this;
        }

        public Stub Tracks(string baseUrl, string id, string json)
        {
            Routes[$"{baseUrl}/playlists/pretty/{id}.json"] =
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (requestsLock)
                Requests.Add(url);
            if (AsyncRoutes.TryGetValue(url, out var respondAsync))
                return respondAsync(cancellationToken);
            return Task.FromResult(Routes.TryGetValue(url, out var respond)
                ? respond()
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static SpotifyPlaylistArchiveClient CreateClient(Stub stub, params string[] sources) =>
        CreateClient(stub, new MemoryCache(new MemoryCacheOptions()), sources);

    private static SpotifyPlaylistArchiveClient CreateClient(Stub stub, IMemoryCache cache, params string[] sources) =>
        new(new HttpClient(stub),
            cache,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/s",
                DestinationDirectory = "/d",
                SpotifyPlaylistArchiveSources = sources,
            }),
            NullLogger<SpotifyPlaylistArchiveClient>.Instance);

    [Fact]
    public async Task Browse_AFailingSourceIsSkipped_AndTheOthersStillMerge()
    {
        var stub = new Stub().Metadata(Old, Metadata((IdB, "Only old", 5))).FailMetadata(New);

        var playlists = await CreateClient(stub, Old, New).BrowseAsync(null, 10, default);

        Assert.Equal(["Only old"], playlists!.Select(p => p.Name));
    }

    [Fact]
    public async Task Browse_EverySourceFailing_IsNull_AndIsNotRetriedWithinTheMinute()
    {
        var stub = new Stub().FailMetadata(Old).FailMetadata(New);
        var client = CreateClient(stub, Old, New);

        Assert.Null(await client.BrowseAsync(null, 10, default));
        var requests = stub.Requests.Count;
        Assert.Null(await client.BrowseAsync("rap", 10, default));

        Assert.Equal(requests, stub.Requests.Count);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("37i9dQZF1DXcBWIGoYBM5")]
    [InlineData("")]
    public async Task AnIdThatIsNotASpotifyId_IsNeverFetched(string id)
    {
        var stub = new Stub().Metadata(Old, Metadata((IdA, "A", 1)));
        var client = CreateClient(stub, Old);

        Assert.Null(await client.FindAsync(id, default));
        Assert.Null(await client.GetTracksAsync(id, default));
        Assert.Null(await client.GetCoverUrlAsync(id, default));

        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task GetTracks_DoesNotFallBackToAnOlderSourcesStaleCopy()
    {
        var stub = new Stub()
            .Metadata(Old, Metadata((IdA, "A", 1)))
            .Metadata(New, Metadata((IdA, "A", 1)))
            .Tracks(Old, IdA, TracksFile("From old"));

        Assert.Null(await CreateClient(stub, Old, New).GetTracksAsync(IdA, default));
        Assert.DoesNotContain($"{Old}/playlists/pretty/{IdA}.json", stub.Requests);
    }

    [Fact]
    public async Task ARepoThatIsGone_IsSkipped_AndTheCatalogIsKeptForItsFullLifetime()
    {
        var stub = new Stub()
            .Metadata(New, Metadata((IdA, "A", 1)))
            .Tracks(New, IdA, TracksFile("From new"));
        var clock = new ManualSystemClock();
        var client = CreateClient(stub, new MemoryCache(new MemoryCacheOptions { Clock = clock }), Old, New);

        Assert.Equal("From new", Assert.Single((await client.GetTracksAsync(IdA, default))!.Tracks).Title);
        var metadataReads = stub.Requests.Count(r => r.EndsWith(".json.br"));
        clock.Advance(TimeSpan.FromMinutes(2));
        await client.BrowseAsync("a", 10, default);

        Assert.Equal(2, metadataReads);
        Assert.Equal(metadataReads, stub.Requests.Count(r => r.EndsWith(".json.br")));
    }

    [Fact]
    public async Task GetCover_ReadsTheOEmbedThumbnail_AndIsNullWhenItFails()
    {
        var stub = new Stub();
        stub.Routes[$"https://open.spotify.com/oembed?url=https://open.spotify.com/playlist/{IdA}"] =
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "thumbnail_url": "https://image-cdn.spotifycdn.com/x" }""") };
        var client = CreateClient(stub, Old);

        Assert.Equal("https://image-cdn.spotifycdn.com/x", await client.GetCoverUrlAsync(IdA, default));
        Assert.Null(await client.GetCoverUrlAsync(IdB, default));
    }

    [Fact]
    public async Task GetCover_AskedForTwiceWhileWaitingItsTurn_KeepsTheCoverItFound()
    {
        const string OEmbed = "https://open.spotify.com/oembed?url=https://open.spotify.com/playlist/";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub();
        // Enough slow lookups to take every slot, so both calls for IdA have to wait.
        var busy = Enumerable.Range(0, 6).Select(i => $"{IdB[..^1]}{i}").ToList();
        foreach (var id in busy)
            stub.AsyncRoutes[OEmbed + id] = async ct =>
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            };
        // Found the first time only: a second lookup would lose the cover. Either call can make the first
        // one, and both can get a slot at once, so a second lookup answers after the cover is stored.
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = 0;
        stub.AsyncRoutes[OEmbed + IdA] = async ct =>
        {
            if (Interlocked.Increment(ref lookups) == 1)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "thumbnail_url": "https://image-cdn.spotifycdn.com/x" }"""),
                };
            await stored.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var client = CreateClient(stub, Old);

        var slow = busy.Select(id => client.GetCoverUrlAsync(id, default)).ToList();
        var first = client.GetCoverUrlAsync(IdA, default);
        var second = client.GetCoverUrlAsync(IdA, default);
        release.SetResult();
        await Task.WhenAll(slow);
        await Task.WhenAny(first, second);
        stored.SetResult();

        Assert.Equal("https://image-cdn.spotifycdn.com/x", await first);
        Assert.Equal("https://image-cdn.spotifycdn.com/x", await second);
        Assert.Equal("https://image-cdn.spotifycdn.com/x", await client.GetCoverUrlAsync(IdA, default));
    }

    [Fact]
    public async Task ConfiguredSources_ReplaceTheBuiltInRepos()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MusicEnricher:SpotifyPlaylistArchiveSources:0"] = New,
            })
            .Build();
        var options = new MusicEnricherOptions { SourceDirectory = "/s", DestinationDirectory = "/d" };
        config.GetSection("MusicEnricher").Bind(options);
        var stub = new Stub().Metadata(New, Metadata((IdA, "A", 1)));
        var client = CreateClient(stub, options.SpotifyPlaylistArchiveSources);

        await client.BrowseAsync(null, 10, default);

        Assert.Equal([$"{New}/playlists/metadata/metadata-full.json.br"], stub.Requests);
    }

    [Fact]
    public async Task Browse_ParallelFetchesPreserveOldestFirstMergePrecedence_WhenNewerFinishesFirst()
    {
        var newFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub();

        stub.AsyncRoutes[$"{Old}/playlists/metadata/metadata-full.json.br"] = async ct =>
        {
            await newFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return MetadataResponse(Metadata((IdA, "Old name", 1), (IdB, "Only old", 5)));
        };
        stub.AsyncRoutes[$"{New}/playlists/metadata/metadata-full.json.br"] = _ =>
        {
            newFinished.TrySetResult();
            return Task.FromResult(MetadataResponse(Metadata((IdA, "New name", 9))));
        };

        var playlists = await CreateClient(stub, Old, New).BrowseAsync(null, 10, default);

        Assert.Equal([("New name", New), ("Only old", Old)], playlists!.Select(p => (p.Name, p.SourceBaseUrl)));
    }

    [Fact]
    public async Task GetTracks_ParallelFetchesPreserveNewestFailedSourceBlocking_WhenNewerFailsBeforeOlderFinishes()
    {
        var newFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub().Tracks(Old, IdA, TracksFile("From old"));

        stub.AsyncRoutes[$"{Old}/playlists/metadata/metadata-full.json.br"] = async ct =>
        {
            await newFailed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return MetadataResponse(Metadata((IdA, "Old name", 1)));
        };
        stub.AsyncRoutes[$"{New}/playlists/metadata/metadata-full.json.br"] = _ =>
        {
            newFailed.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };

        var client = CreateClient(stub, Old, New);

        Assert.NotNull(await client.FindAsync(IdA, default));
        Assert.Null(await client.GetTracksAsync(IdA, default));
    }

    [Fact]
    public async Task Browse_SingleFlightCoalescing_CancellingOneCallerDoesNotCancelOtherWaiters()
    {
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub();

        stub.AsyncRoutes[$"{Old}/playlists/metadata/metadata-full.json.br"] = async ct =>
        {
            fetchStarted.TrySetResult();
            await releaseFetch.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return MetadataResponse(Metadata((IdA, "Shared", 10)));
        };

        var client = CreateClient(stub, Old);
        using var caller1Cts = new CancellationTokenSource();
        var caller1 = client.BrowseAsync(null, 10, caller1Cts.Token);
        await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var caller2 = client.BrowseAsync(null, 10, default);

        caller1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller1);

        releaseFetch.TrySetResult();
        var result = await caller2;

        Assert.Equal(["Shared"], result!.Select(p => p.Name));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Browse_FaultedRefreshClearsInFlightTask_SoNextCallCanSucceed()
    {
        var attempts = 0;
        var stub = new Stub();
        stub.AsyncRoutes[$"{Old}/playlists/metadata/metadata-full.json.br"] = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                return Task.FromException<HttpResponseMessage>(new InvalidOperationException("boom"));

            return Task.FromResult(MetadataResponse(Metadata((IdA, "Recovered", 42))));
        };

        var client = CreateClient(stub, Old);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BrowseAsync(null, 10, default));
        var playlists = await client.BrowseAsync(null, 10, default);

        Assert.Equal(["Recovered"], playlists!.Select(p => p.Name));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task GetTracks_AndBrowse_TreatNonCallerOperationCanceledExceptionAsFailure()
    {
        var stub = new Stub()
            .Metadata(Old, Metadata((IdA, "Old", 1)));
        stub.AsyncRoutes[$"{New}/playlists/metadata/metadata-full.json.br"] = _ =>
            Task.FromException<HttpResponseMessage>(new OperationCanceledException("simulated timeout"));

        var client = CreateClient(stub, Old, New);

        Assert.NotNull(await client.FindAsync(IdA, default));
        // New timed out, so Old's tracklist must still be blocked by NewestFailedSource.
        Assert.Null(await client.GetTracksAsync(IdA, default));

        var trackStub = new Stub().Metadata(Old, Metadata((IdA, "Old", 1)));
        trackStub.AsyncRoutes[$"{Old}/playlists/pretty/{IdA}.json"] = _ =>
            Task.FromException<HttpResponseMessage>(new OperationCanceledException("simulated track timeout"));

        Assert.Null(await CreateClient(trackStub, Old).GetTracksAsync(IdA, default));
    }

    [Fact]
    public async Task Browse_MatchesArchiveFormatSearch_AcrossQueriesTiesAndLimits()
    {
        const string id1 = "37i9dQZF1DX00000000001";
        const string id2 = "37i9dQZF1DX00000000002";
        const string id3 = "37i9dQZF1DX00000000003";
        const string id4 = "37i9dQZF1DX00000000004";

        var json = $$"""
            {
              "{{id3}}": { "description": "The hottest 50.", "num_followers": 100, "original_name": "Today’s Top Hits", "owner": { "name": "Spotify" }, "snapshot_id": "s1", "unique_name": "Today’s Top Hits" },
              "{{id2}}": { "description": "Chill café vibes", "num_followers": 100, "original_name": "Same Name", "owner": { "name": "Spotify" }, "snapshot_id": "s2", "unique_name": "Same Name" },
              "{{id1}}": { "description": "Chill café vibes", "num_followers": 100, "original_name": "same name", "owner": { "name": "Spotify" }, "snapshot_id": "s3", "unique_name": "same name" },
              "{{id4}}": { "description": "Rock anthems", "num_followers": 500, "original_name": "Don't Stop", "owner": { "name": "Spotify" }, "snapshot_id": "s4", "unique_name": "Don't Stop" }
            }
            """;

        var stub = new Stub().Metadata(Old, json);
        var client = CreateClient(stub, Old);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var parsed = await ArchiveFormat.ParseMetadataAsync(ms, Old);
        var merged = ArchiveFormat.Merge([parsed]);

        string?[] queries = [null, "", "   ", "same", "todays hottest", "cafe chill", "dont rock", "missing"];
        int[] limits = [-1, 0, 1, 2, 10];

        foreach (var query in queries)
        {
            foreach (var limit in limits)
            {
                var expected = ArchiveFormat.Search(merged.Values, query, limit);
                var actual = await client.BrowseAsync(query, limit, default);
                Assert.NotNull(actual);
                Assert.Equal(expected, actual);
            }
        }
    }
}
