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
        var handler = new StubHandler("""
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

    [Fact]
    public async Task GetAlbumAsync_ServesTheEmbeddedList_AndDoesNotRememberIt_WhenPagingFails()
    {
        var handler = new RoutingHandler(url => url.AbsolutePath.EndsWith("/tracks") ? """{ "error": { "code": 800 } }""" : BigAlbum);
        var service = CreateService(handler);

        var first = await service.GetAlbumAsync("9");
        await service.GetAlbumAsync("9");

        Assert.Single(first!.Tracks);
        Assert.Equal(4, handler.Urls.Count);
    }

    [Fact]
    public async Task GetAlbumAsync_ASmallAlbum_NeedsNoSecondRequest()
    {
        var handler = new RoutingHandler(_ => """{ "id": 1, "title": "Small", "nb_tracks": 1, "tracks": { "data": [ { "id": 1, "title": "t", "duration": 1 } ] } }""");

        var album = await CreateService(handler).GetAlbumAsync("1");

        Assert.Single(album!.Tracks);
        Assert.Single(handler.Urls);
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

    private sealed class RoutingHandler(Func<Uri, string> body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<Uri> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status)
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
