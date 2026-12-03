using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Deezer;

public class DeezerAlbumLookupTests
{
    [Fact]
    public async Task GetAlbumAsync_ParsesTracklistAndConvertsSecondsToMs()
    {
        const string tracks = """
            { "data": [
              { "id": 1, "title": "One More Time", "duration": 320, "track_position": 1, "disk_number": 1 },
              { "id": 2, "title": "Aerodynamic", "duration": 210, "track_position": 2, "disk_number": 1 } ] }
            """;
        var handler = new RoutingHandler(url => url.AbsolutePath.EndsWith("/tracks") ? tracks : """
            {
              "id": 302127,
              "title": "Discovery",
              "release_date": "2001-03-07",
              "cover_xl": "https://cover/xl.jpg",
              "artist": { "name": "Daft Punk" },
              "tracks": {
                "data": [
                  { "id": 1, "title": "One More Time", "duration": 320, "track_position": 1, "disk_number": 1 },
                  { "id": 2, "title": "Aerodynamic", "duration": 210, "track_position": 2, "disk_number": 1 }
                ]
              }
            }
            """);

        var album = await CreateService(handler).GetAlbumAsync("302127");

        Assert.NotNull(album);
        Assert.Equal("302127", album!.Id);
        Assert.Equal("Discovery", album.Title);
        Assert.Equal("Daft Punk", album.Artist);
        Assert.Equal(2001, album.Year);
        Assert.Equal("https://cover/xl.jpg", album.CoverUrl);
        Assert.Equal(2, album.Tracks.Count);
        // Deezer reports seconds; the service converts to milliseconds.
        Assert.Equal(320000, album.Tracks[0].DurationMs);
        Assert.Equal((1, 1, "One More Time"), (album.Tracks[0].DiscNumber, album.Tracks[0].TrackNumber, album.Tracks[0].Title));
    }

    [Fact]
    public async Task SearchAlbumIdAsync_ReturnsFirstHit()
    {
        var handler = new StubHandler("""{"data":[{"id":302127,"title":"Discovery"},{"id":999,"title":"Other"}]}""");
        var id = await CreateService(handler).SearchAlbumIdAsync("Daft Punk", "Discovery");
        Assert.Equal("302127", id);
    }

    [Fact]
    public async Task LookupById_ParsesContributorsIntoDiscreteArtists()
    {
        // The full track detail carries the per-artist credit ("contributors"); the search payload
        // only has the single primary artist. Names are deduped (Deezer repeats the primary).
        var handler = new StubHandler("""
            {
              "id": 1,
              "title": "née-nah",
              "duration": 220,
              "isrc": "USUM72316851",
              "artist": { "name": "21 Savage" },
              "album": { "title": "american dream" },
              "contributors": [
                { "name": "21 Savage", "role": "Main" },
                { "name": "Travis Scott", "role": "Featured" },
                { "name": "Metro Boomin", "role": "Featured" },
                { "name": "21 savage", "role": "Main" }
              ]
            }
            """);

        var track = await CreateService(handler).LookupByIdAsync("1");

        Assert.NotNull(track);
        Assert.Equal("21 Savage; Travis Scott; Metro Boomin", track!.Artists);
    }

    [Fact]
    public async Task LookupById_NoContributors_LeavesArtistsNull()
    {
        var handler = new StubHandler("""
            {
              "id": 1,
              "title": "Solo Song",
              "duration": 200,
              "artist": { "name": "Alice" },
              "album": { "title": "Album" }
            }
            """);

        var track = await CreateService(handler).LookupByIdAsync("1");

        Assert.NotNull(track);
        Assert.Null(track!.Artists);
    }

    private const string BigAlbum = """
        { "id": 9, "title": "Big", "nb_tracks": 3, "record_type": "album", "artist": { "id": 5, "name": "A" },
          "tracks": { "data": [ { "id": 1, "title": "t1", "duration": 1 } ] } }
        """;

    private const string BigAlbumTracks = """
        { "data": [
          { "id": 1, "title": "t1", "duration": 1, "track_position": 1, "disk_number": 1 },
          { "id": 2, "title": "t2", "duration": 1, "track_position": 1, "disk_number": 2 },
          { "id": 3, "title": "t3", "duration": 1, "track_position": 2, "disk_number": 2 } ], "total": 3 }
        """;

    [Fact]
    public async Task GetAlbumAsync_PagesTheTracklist_WhenTheEmbeddedListIsShort_AndRemembersIt()
    {
        var handler = new RoutingHandler(url => url.AbsolutePath.EndsWith("/tracks") ? BigAlbumTracks : BigAlbum);
        var service = CreateService(handler);

        var first = await service.GetAlbumAsync("9");
        var second = await service.GetAlbumAsync("9");

        Assert.Equal([(1, 1), (2, 1), (2, 2)], first!.Tracks.Select(t => (t.DiscNumber, t.TrackNumber)));
        Assert.Same(first, second);
        Assert.Equal(2, handler.Urls.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{ "error": { "code": 800 } }""")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    public async Task GetAlbumAsync_Throws_AndRemembersNothing_WhenATracklistPageCannotBeRead(HttpStatusCode status, string body)
    {
        var handler = new RoutingHandler(
            url => url.AbsolutePath.EndsWith("/tracks") ? body : BigAlbum,
            url => url.AbsolutePath.EndsWith("/tracks") ? status : HttpStatusCode.OK);
        var service = CreateService(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => service.GetAlbumAsync("9"));
        await Assert.ThrowsAsync<HttpRequestException>(() => service.GetAlbumAsync("9"));

        // Nothing was remembered, so the second read asked Deezer again.
        Assert.Equal(4, handler.Urls.Count);
    }

    [Fact]
    public async Task GetAlbumAsync_Throws_WhenAPagePromisesMoreButHoldsNothing()
    {
        const string tracks = """{ "data": [], "next": "https://api.deezer.com/album/9/tracks?index=100" }""";
        var handler = new RoutingHandler(url => url.AbsolutePath.EndsWith("/tracks") ? tracks : BigAlbum);

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(handler).GetAlbumAsync("9"));
    }

    [Fact]
    public async Task GetAlbumAsync_ReadsDiscAndPosition_EvenWhenTheWholeAlbumIsEmbedded()
    {
        const string album = """
            { "id": 1, "title": "Two discs", "nb_tracks": 2,
              "tracks": { "data": [ { "id": 1, "title": "a", "duration": 1 }, { "id": 2, "title": "b", "duration": 1 } ] } }
            """;
        const string tracks = """
            { "data": [
              { "id": 1, "title": "a", "duration": 1, "track_position": 1, "disk_number": 1 },
              { "id": 2, "title": "b", "duration": 1, "track_position": 1, "disk_number": 2 } ] }
            """;
        var handler = new RoutingHandler(url => url.AbsolutePath.EndsWith("/tracks") ? tracks : album);

        var read = await CreateService(handler).GetAlbumAsync("1");

        Assert.Equal([(1, 1), (2, 1)], read!.Tracks.Select(t => (t.DiscNumber, t.TrackNumber)));
    }

    [Fact]
    public async Task GetAlbumAsync_IsNull_WhenDeezerHasNoSuchAlbum()
    {
        var handler = new RoutingHandler(_ => """{ "error": { "type": "DataException", "code": 800 } }""");

        Assert.Null(await CreateService(handler).GetAlbumAsync("1"));
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task GetAlbumAsync_Throws_WhenDeezerAnswersAnHttpError()
    {
        var handler = new RoutingHandler(_ => "", HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(handler).GetAlbumAsync("1"));
    }

    [Fact]
    public async Task GetAlbumCoverUrlAsync_ReadsTheAlbumAlone()
    {
        var handler = new RoutingHandler(_ => BigAlbum.Replace("\"id\": 9,", "\"id\": 9, \"cover_xl\": \"https://c/xl.jpg\","));

        Assert.Equal("https://c/xl.jpg", await CreateService(handler).GetAlbumCoverUrlAsync("9"));
        Assert.Equal("/album/9", Assert.Single(handler.Urls).AbsolutePath);
    }

    [Fact]
    public async Task SearchAlbumsAsync_AsksForTheCallersLimit_AndRemembersTheAnswer()
    {
        var handler = new RoutingHandler(_ => """{ "data": [ { "id": 1, "title": "T", "nb_tracks": 3, "record_type": "ep", "artist": { "id": 2, "name": "A" } } ] }""");
        var service = CreateService(handler);

        var first = await service.SearchAlbumsAsync("t a", 8);
        await service.SearchAlbumsAsync("t a", 8);

        Assert.Equal(("ep", 3), (first[0].RecordType, first[0].TrackCount));
        Assert.Single(handler.Urls);
        Assert.Contains("limit=8", handler.Urls[0].Query);
    }

    [Fact]
    public async Task GetArtistTopTracksAsync_ReadsTheTopList_AndNullMeansItCouldNotBeRead()
    {
        var top = new RoutingHandler(_ => """{ "data": [ { "id": 1, "title": "Hit", "duration": 2, "artist": { "id": 27, "name": "A" }, "album": { "id": 3, "title": "Alb" } } ] }""");
        var tracks = await CreateService(top).GetArtistTopTracksAsync("27", 10);
        Assert.Equal(("1", "3", "27"), (tracks![0].Id, tracks[0].AlbumId, tracks[0].ArtistId));
        Assert.Equal("/artist/27/top", top.Urls[0].AbsolutePath);

        var failing = new RoutingHandler(_ => "", HttpStatusCode.InternalServerError);
        Assert.Null(await CreateService(failing).GetArtistTopTracksAsync("27", 10));
    }

    private sealed class RoutingHandler(Func<Uri, string> body, Func<Uri, HttpStatusCode>? status = null) : HttpMessageHandler
    {
        public RoutingHandler(Func<Uri, string> body, HttpStatusCode status) : this(body, _ => status) { }

        public List<Uri> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status?.Invoke(request.RequestUri!) ?? HttpStatusCode.OK)
            {
                Content = new StringContent(body(request.RequestUri!), Encoding.UTF8, "application/json"),
            });
        }
    }

    private static DeezerCatalogService CreateService(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/s",
            DestinationDirectory = "/d",
            DeezerApiRequestsPerSecond = 20,
        });
        return new DeezerCatalogService(httpClient, new MemoryCache(new MemoryCacheOptions()), opts, NullLogger<DeezerCatalogService>.Instance);
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
