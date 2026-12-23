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
            Routes[$"{baseUrl}/playlists/metadata/metadata-full.json.br"] =
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Brotli(json)) };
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
        new(new HttpClient(stub),
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/s",
                DestinationDirectory = "/d",
                SpotifyPlaylistArchiveSources = sources,
            }),
            NullLogger<SpotifyPlaylistArchiveClient>.Instance);

    [Fact]
    public async Task Browse_MergesTheSources_ALaterOneWins_AndAnOlderOnlyPlaylistStillShows()
    {
        var stub = new Stub()
            .Metadata(Old, Metadata((IdA, "Old name", 1), (IdB, "Only old", 5)))
            .Metadata(New, Metadata((IdA, "New name", 9)));

        var playlists = await CreateClient(stub, Old, New).BrowseAsync(null, 10, default);

        Assert.Equal([("New name", New), ("Only old", Old)], playlists!.Select(p => (p.Name, p.SourceBaseUrl)));
    }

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

    [Fact]
    public async Task Browse_DownloadsTheCatalogOnce_ForConcurrentRequests()
    {
        var stub = new Stub().Metadata(Old, Metadata((IdA, "A", 1)));
        var client = CreateClient(stub, Old);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.BrowseAsync(null, 10, default)));

        Assert.Single(stub.Requests);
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
    public async Task GetTracks_ReadsOnlyTheSourceWhoseSnapshotTheCatalogHolds()
    {
        var stub = new Stub()
            .Metadata(Old, Metadata((IdA, "A", 1)))
            .Metadata(New, Metadata((IdA, "A", 1)))
            .Tracks(New, IdA, TracksFile("From new"))
            .Tracks(Old, IdA, TracksFile("From old"));

        var result = await CreateClient(stub, Old, New).GetTracksAsync(IdA, default);

        Assert.Equal("From new", Assert.Single(result!.Tracks).Title);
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
    public async Task GetTracks_WhenANewerSourceFailedToLoad_DoesNotServeTheOlderSourcesCopy()
    {
        var stub = new Stub()
            .Metadata(Old, Metadata((IdA, "A", 1)))
            .FailMetadata(New)
            .Tracks(Old, IdA, TracksFile("From old"));
        var client = CreateClient(stub, Old, New);

        Assert.NotNull(await client.FindAsync(IdA, default));
        Assert.Null(await client.GetTracksAsync(IdA, default));
    }

    [Fact]
    public async Task ARepoThatIsGone_IsSkipped_AndTheCatalogIsKeptForItsFullLifetime()
    {
        var stub = new Stub()
            .Metadata(New, Metadata((IdA, "A", 1)))
            .Tracks(New, IdA, TracksFile("From new"));
        var client = CreateClient(stub, Old, New);

        Assert.Equal("From new", Assert.Single((await client.GetTracksAsync(IdA, default))!.Tracks).Title);
        var metadataReads = stub.Requests.Count(r => r.EndsWith(".json.br"));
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
        // Found the first time only: a second lookup would lose the cover.
        var lookups = 0;
        stub.Routes[OEmbed + IdA] = () => new HttpResponseMessage(Interlocked.Increment(ref lookups) == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{ "thumbnail_url": "https://image-cdn.spotifycdn.com/x" }"""),
        };
        var client = CreateClient(stub, Old);

        var slow = busy.Select(id => client.GetCoverUrlAsync(id, default)).ToList();
        var first = client.GetCoverUrlAsync(IdA, default);
        var second = client.GetCoverUrlAsync(IdA, default);
        release.SetResult();
        await Task.WhenAll(slow);

        Assert.Equal("https://image-cdn.spotifycdn.com/x", await first);
        await second;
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
        var client = new SpotifyPlaylistArchiveClient(new HttpClient(stub), new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<SpotifyPlaylistArchiveClient>.Instance);

        await client.BrowseAsync(null, 10, default);

        Assert.Equal([$"{New}/playlists/metadata/metadata-full.json.br"], stub.Requests);
    }

    [Fact]
    public async Task NoConfiguredSources_ReadsBothBuiltInRepos_OldestFirst()
    {
        var stub = new Stub();

        await CreateClient(stub).BrowseAsync(null, 10, default);

        Assert.Equal(
            SpotifyPlaylistArchiveClient.DefaultSources.Select(s => $"{s}/playlists/metadata/metadata-full.json.br"),
            stub.Requests);
    }

    [Fact]
    public async Task Browse_FetchesConfiguredSourcesInParallel()
    {
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub();

        // Each source waits for the other to start before completing; sequential fetches would deadlock/timeout.
        stub.AsyncRoutes[$"{Old}/playlists/metadata/metadata-full.json.br"] = async ct =>
        {
            oldStarted.TrySetResult();
            await newStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Brotli(Metadata((IdB, "Only old", 5)))) };
        };
        stub.AsyncRoutes[$"{New}/playlists/metadata/metadata-full.json.br"] = async ct =>
        {
            newStarted.TrySetResult();
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Brotli(Metadata((IdA, "New name", 9)))) };
        };

        var playlists = await CreateClient(stub, Old, New).BrowseAsync(null, 10, default);

        Assert.Equal([("New name", New), ("Only old", Old)], playlists!.Select(p => (p.Name, p.SourceBaseUrl)));
    }

    [Fact]
    public async Task Browse_ParallelFetchesPreserveOldestFirstMergePrecedence_WhenNewerFinishesFirst()
    {
        var newFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub();

        stub.AsyncRoutes[$"{Old}/playlists/metadata/metadata-full.json.br"] = async ct =>
        {
            await newFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Brotli(Metadata((IdA, "Old name", 1), (IdB, "Only old", 5)))),
            };
        };
        stub.AsyncRoutes[$"{New}/playlists/metadata/metadata-full.json.br"] = _ =>
        {
            newFinished.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Brotli(Metadata((IdA, "New name", 9)))),
            });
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
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Brotli(Metadata((IdA, "Old name", 1)))),
            };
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
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Brotli(Metadata((IdA, "Shared", 10)))),
            };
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
    public async Task Browse_AlreadyCancelledCaller_ThrowsWithoutStartingFetch()
    {
        var stub = new Stub().Metadata(Old, Metadata((IdA, "A", 1)));
        var client = CreateClient(stub, Old);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.BrowseAsync(null, 10, cts.Token));

        Assert.Empty(stub.Requests);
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

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Brotli(Metadata((IdA, "Recovered", 42)))),
            });
        };

        var client = CreateClient(stub, Old);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BrowseAsync(null, 10, default));
        var playlists = await client.BrowseAsync(null, 10, default);

        Assert.Equal(["Recovered"], playlists!.Select(p => p.Name));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task GetTracks_CancelsPromptlyDuringAsyncStreamParsing_WhenCallerCancels()
    {
        var streamReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new Stub().Metadata(Old, Metadata((IdA, "A", 1)));
        stub.Routes[$"{Old}/playlists/pretty/{IdA}.json"] = () =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingAsyncStream(streamReadStarted)),
            };

        var client = CreateClient(stub, Old);
        using var cts = new CancellationTokenSource();
        var task = client.GetTracksAsync(IdA, cts.Token);

        await streamReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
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

    private sealed class BlockingAsyncStream(TaskCompletionSource readStarted) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("Synchronous Read should not be called.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            readStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
