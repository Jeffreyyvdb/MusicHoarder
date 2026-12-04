using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Tests.Deezer;

namespace MusicHoarder.Api.Tests.Catalog;

public class CatalogBrowseTests
{
    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static DeezerAlbumTrackItem Item(string id, int disc, int position, string? artist = null) =>
        new(disc, position, $"Song {id}", 200_000, id, artist, artist is null ? null : "99", HasPreview: true);

    private static DeezerAlbumDetail Album(params DeezerAlbumTrackItem[] tracks) =>
        new("7", "Discovery", "Daft Punk", 2001, "https://cdn/xl.jpg", tracks, ArtistId: "27",
            RecordType: "album", ReleaseDate: new DateOnly(2001, 3, 7), Explicit: true, TrackCount: tracks.Length);

    private static Task<IResult> GetAlbum(string id, FakeDeezerCatalogService deezer, MusicHoarderDbContext db,
        IProviderRegistry? registry = null) =>
        CatalogEndpoints.GetAlbum(id, deezer, db, NullLogger<CatalogTrack>.Instance, default, registry);

    private static Task<IResult> GetArtist(string id, FakeDeezerCatalogService deezer, MusicHoarderDbContext db,
        TimeProvider? time = null) =>
        CatalogEndpoints.GetArtist(id, deezer, db, NullLogger<CatalogTrack>.Instance, default, time: time);

    private static Task<IResult> Search(FakeDeezerCatalogService deezer, MusicHoarderDbContext db) =>
        CatalogEndpoints.Search("daft punk", deezer, db, NullLogger<CatalogTrack>.Instance, default);

    private static DeezerCatalogTrack Track(string id, string album = "Alb") =>
        new(id, $"Hit {id}", "Daft Punk", album, null, null, 200_000, null, AlbumId: "7", ArtistId: "27", PreviewUrl: "https://p/x.mp3");

    private static DeezerArtistRelease Release(string id, string title, string type, string? date, bool isExplicit = false) =>
        new(id, title, type, date is null ? null : DateOnly.Parse(date), $"https://cdn/{id}.jpg", isExplicit);

    private static int Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode!.Value;

    private static string ErrorOf(IResult result) =>
        JsonSerializer.Serialize(((IValueHttpResult)result).Value);

    private sealed class Registry(bool enabled) : IProviderRegistry
    {
        public event Action<ProviderCategory>? Changed { add { } remove { } }
        public Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default) => Task.FromResult(enabled);
        public Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<T>> GetEnabledAsync<T>(ProviderCategory category, IEnumerable<T> candidates, Func<T, string> moduleIdOf, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(ProviderCategory category, IReadOnlyList<string> orderedModuleIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> WaitForChangeOrDelayAsync(ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null) => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // --- Search ---

    [Fact]
    public async Task Search_AnswersArtistsAlbumsAndTracks_WithTheirCaps()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.SearchResults.Add(Track("1"));
        deezer.ArtistSearchResults.AddRange(Enumerable.Range(1, 6)
            .Select(i => new DeezerArtistCandidate($"Artist {i}", $"https://cdn/a{i}.jpg", i.ToString(), Fans: 10 * i, AlbumCount: i)));
        deezer.AlbumSearchResults.AddRange(Enumerable.Range(1, 12)
            .Select(i => new DeezerAlbumCandidate(i.ToString(), $"Album {i}", "Daft Punk", "27", "https://cdn/c.jpg", i == 1 ? "compile" : "ep", 5, true)));

        var ok = Assert.IsType<Ok<CatalogSearchResponse>>(await Search(deezer, db));

        Assert.Equal(CatalogEndpoints.MaxArtistHits, ok.Value!.Artists.Count);
        Assert.Equal(new CatalogArtistHit("1", "Artist 1", "https://cdn/a1.jpg", 10, 1), ok.Value.Artists[0]);
        Assert.Equal(CatalogEndpoints.MaxAlbumHits, ok.Value.Albums.Count);
        Assert.Equal(new CatalogAlbumHit("1", "Album 1", "Daft Punk", "27", "https://cdn/c.jpg", "compilation", 5, true), ok.Value.Albums[0]);
        Assert.Equal("ep", ok.Value.Albums[1].Kind);
        var track = Assert.Single(ok.Value.Tracks);
        Assert.Equal(("7", "27"), (track.AlbumId, track.ArtistId));
        Assert.Null(track.Position);
    }

    [Fact]
    public async Task Search_AFailedArtistSearch_LeavesThatListEmpty_AndKeepsTheRest()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService { ArtistSearchFailure = new HttpRequestException("down") };
        deezer.SearchResults.Add(Track("1"));
        deezer.AlbumSearchResults.Add(new DeezerAlbumCandidate("5", "Alb", "A"));

        var ok = Assert.IsType<Ok<CatalogSearchResponse>>(await Search(deezer, db));

        Assert.Empty(ok.Value!.Artists);
        Assert.Single(ok.Value.Albums);
        Assert.Single(ok.Value.Tracks);
    }

    [Fact]
    public async Task Search_AFailedAlbumSearch_LeavesThatListEmpty_AndKeepsTheRest()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService
        {
            AlbumSearchFailure = new MusicHoarder.Api.Enrichment.ProviderRateLimitedException(TimeSpan.FromSeconds(5)),
        };
        deezer.SearchResults.Add(Track("1"));
        deezer.ArtistSearchResults.Add(new DeezerArtistCandidate("A", null, "1"));

        var ok = Assert.IsType<Ok<CatalogSearchResponse>>(await Search(deezer, db));

        Assert.Empty(ok.Value!.Albums);
        Assert.Single(ok.Value.Artists);
        Assert.Single(ok.Value.Tracks);
    }

    [Fact]
    public async Task Search_AFailedTrackSearch_Answers502_EvenWhenTheOthersWork()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService { SearchFailure = new HttpRequestException("down") };
        deezer.ArtistSearchResults.Add(new DeezerArtistCandidate("A", null, "1"));

        var result = await Search(deezer, db);

        Assert.Equal(StatusCodes.Status502BadGateway, Status(result));
        Assert.Contains("catalog_unavailable", ErrorOf(result));
    }

    [Fact]
    public async Task Search_ASwitchedOffProvider_Answers503()
    {
        await using var db = NewContext();

        var result = await CatalogEndpoints.Search("daft punk", new FakeDeezerCatalogService(), db,
            NullLogger<CatalogTrack>.Instance, default, new Registry(enabled: false));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Status(result));
        Assert.Contains("provider_disabled", ErrorOf(result));
    }

    // --- Album ---

    [Fact]
    public async Task Album_ListsTracksInDiscAndPositionOrder_CarryingTheAlbumsIdentity()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["7"] = Album(Item("3", 2, 1), Item("1", 1, 1), Item("2", 1, 2, artist: "Guest"), Item("4", 2, 2));

        var ok = Assert.IsType<Ok<CatalogAlbum>>(await GetAlbum("7", deezer, db));

        var album = ok.Value!;
        Assert.Equal(("7", "Discovery", "Daft Punk", "27", "2001-03-07", "album", true),
            (album.DeezerId, album.Title, album.Artist, album.ArtistId, album.ReleaseDate, album.Kind, album.Explicit));
        Assert.Equal(["1", "2", "3", "4"], album.Tracks.Select(t => t.DeezerId));
        Assert.Equal([(1, 1), (1, 2), (2, 1), (2, 2)], album.Tracks.Select(t => (t.Disc!.Value, t.Position!.Value)));
        Assert.All(album.Tracks, t => Assert.Equal(("Discovery", "7", "https://cdn/xl.jpg"), (t.Album, t.AlbumId, t.CoverUrl)));
        Assert.Equal(["Daft Punk", "Guest", "Daft Punk", "Daft Punk"], album.Tracks.Select(t => t.Artist));
        Assert.Equal(["27", "99", "27", "27"], album.Tracks.Select(t => t.ArtistId));
        Assert.All(album.Tracks, t => Assert.True(t.HasPreview));
    }

    [Fact]
    public async Task Album_ASongOnTheWishlist_ShowsItsStatus()
    {
        await using var db = NewContext();
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId, DeezerTrackId = "2", Title = "t", Artist = "a", Status = WishlistItemStatus.Downloaded,
        });
        await db.SaveChangesAsync();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["7"] = Album(Item("1", 1, 1), Item("2", 1, 2));

        var ok = Assert.IsType<Ok<CatalogAlbum>>(await GetAlbum("7", deezer, db));

        Assert.Equal([null, "Downloaded"], ok.Value!.Tracks.Select(t => t.WishlistStatus));
    }

    [Fact]
    public async Task Album_KeepsALongTracklistWhole()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["7"] = Album(Enumerable.Range(1, 157).Select(i => Item(i.ToString(), 1, i)).ToArray());

        var ok = Assert.IsType<Ok<CatalogAlbum>>(await GetAlbum("7", deezer, db));

        Assert.Equal(157, ok.Value!.Tracks.Count);
    }

    [Fact]
    public async Task Album_AnUnknownId_Answers404()
    {
        await using var db = NewContext();

        var result = await GetAlbum("404", new FakeDeezerCatalogService(), db);

        Assert.Equal(StatusCodes.Status404NotFound, Status(result));
        Assert.Contains("not_found", ErrorOf(result));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("12 3")]
    [InlineData("1/../2")]
    [InlineData("")]
    public async Task Album_AnInvalidId_Answers400_WithoutAskingDeezer(string id)
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService { AlbumFailure = new InvalidOperationException("must not be called") };

        var result = await GetAlbum(id, deezer, db);

        Assert.Equal(StatusCodes.Status400BadRequest, Status(result));
        Assert.Contains("invalid_id", ErrorOf(result));
    }

    [Fact]
    public async Task Album_DeezerBeingUnreachable_Answers502()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService { AlbumFailure = new HttpRequestException("down") };

        var result = await GetAlbum("7", deezer, db);

        Assert.Equal(StatusCodes.Status502BadGateway, Status(result));
        Assert.Contains("catalog_unavailable", ErrorOf(result));
    }

    [Fact]
    public async Task Album_ASwitchedOffProvider_Answers503()
    {
        await using var db = NewContext();
        var deezer = new FakeDeezerCatalogService();
        deezer.Albums["7"] = Album(Item("1", 1, 1));

        var result = await GetAlbum("7", deezer, db, new Registry(enabled: false));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Status(result));
        Assert.Contains("provider_disabled", ErrorOf(result));
    }

    // --- Artist ---

    private static FakeDeezerCatalogService ArtistWorld()
    {
        var deezer = new FakeDeezerCatalogService();
        deezer.ArtistSearchResults.Add(new DeezerArtistCandidate("Daft Punk", "https://cdn/small.jpg", "27", Fans: 5_000_000, AlbumCount: 39,
            PictureUrlLarge: "https://cdn/large.jpg"));
        return deezer;
    }

    [Fact]
    public async Task Artist_AnswersTopTracks_AndReleasesFoldedNewestFirst()
    {
        await using var db = NewContext();
        var deezer = ArtistWorld();
        deezer.TopTracks["27"] = Enumerable.Range(1, 3).Select(i => Track(i.ToString())).ToList();
        deezer.ArtistReleases["27"] =
        [
            Release("1", "Discovery", "album", "2001-03-07"),
            Release("2", "Discovery (Deluxe)", "album", "2001-03-08", isExplicit: true),
            Release("3", "Get Lucky", "single", "2013-04-19"),
            Release("4", "Random Access Memories", "album", "2013-05-17"),
        ];

        var ok = Assert.IsType<Ok<CatalogArtist>>(await GetArtist("27", deezer, db,
            new FixedClock(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero))));

        var artist = ok.Value!;
        Assert.Equal(("27", "Daft Punk", "https://cdn/large.jpg", 5_000_000, 39, false),
            (artist.DeezerId, artist.Name, artist.PictureUrl, artist.Fans, artist.AlbumCount, artist.ReleasesUnavailable));
        Assert.Equal(["1", "2", "3"], artist.TopTracks.Select(t => t.DeezerId));
        Assert.Equal(["Random Access Memories", "Get Lucky", "Discovery"], artist.Releases.Select(r => r.Title));
        var discovery = artist.Releases[2];
        Assert.Equal(("2", "album", "2001-03-07", true, false), (discovery.DeezerId, discovery.Kind, discovery.ReleaseDate, discovery.Explicit, discovery.Upcoming));
    }

    [Fact]
    public async Task Artist_AFutureDatedRelease_IsUpcoming()
    {
        await using var db = NewContext();
        var deezer = ArtistWorld();
        deezer.ArtistReleases["27"] = [Release("1", "Old", "album", "2001-03-07"), Release("2", "Soon", "ep", "2027-01-01")];

        var ok = Assert.IsType<Ok<CatalogArtist>>(await GetArtist("27", deezer, db,
            new FixedClock(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero))));

        Assert.Equal([("Soon", true), ("Old", false)], ok.Value!.Releases.Select(r => (r.Title, r.Upcoming)));
    }

    [Fact]
    public async Task Artist_AnUnreadableReleaseListing_FlagsItInsteadOfPretendingToBeEmpty()
    {
        await using var db = NewContext();
        var deezer = ArtistWorld();
        deezer.TopTracks["27"] = [Track("1")];
        deezer.ArtistReleases["27"] = null;

        var ok = Assert.IsType<Ok<CatalogArtist>>(await GetArtist("27", deezer, db));

        Assert.True(ok.Value!.ReleasesUnavailable);
        Assert.Empty(ok.Value.Releases);
        Assert.Single(ok.Value.TopTracks);
    }

    [Fact]
    public async Task Artist_AFailedReleaseListing_DegradesJustThatPart()
    {
        await using var db = NewContext();
        var deezer = ArtistWorld();
        deezer.TopTracks["27"] = [Track("1")];
        deezer.ReleasesFailure = new HttpRequestException("down");

        var ok = Assert.IsType<Ok<CatalogArtist>>(await GetArtist("27", deezer, db));

        Assert.True(ok.Value!.ReleasesUnavailable);
        Assert.Single(ok.Value.TopTracks);
    }

    [Fact]
    public async Task Artist_FailedTopTracks_LeaveThatListEmpty_AndKeepTheReleases()
    {
        await using var db = NewContext();
        var deezer = ArtistWorld();
        deezer.TopTracksFailure = new HttpRequestException("down");
        deezer.ArtistReleases["27"] = [Release("1", "Discovery", "album", "2001-03-07")];

        var ok = Assert.IsType<Ok<CatalogArtist>>(await GetArtist("27", deezer, db));

        Assert.Empty(ok.Value!.TopTracks);
        Assert.False(ok.Value.ReleasesUnavailable);
        Assert.Single(ok.Value.Releases);
    }

    [Fact]
    public async Task Artist_TopTracksOnTheWishlist_ShowTheirStatus()
    {
        await using var db = NewContext();
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId, DeezerTrackId = "1", Title = "t", Artist = "a", Status = WishlistItemStatus.Pending,
        });
        await db.SaveChangesAsync();
        var deezer = ArtistWorld();
        deezer.TopTracks["27"] = [Track("1"), Track("2")];

        var ok = Assert.IsType<Ok<CatalogArtist>>(await GetArtist("27", deezer, db));

        Assert.Equal(["Pending", null], ok.Value!.TopTracks.Select(t => t.WishlistStatus));
    }

    [Fact]
    public async Task Artist_AnUnknownId_Answers404()
    {
        await using var db = NewContext();

        var result = await GetArtist("404", ArtistWorld(), db);

        Assert.Equal(StatusCodes.Status404NotFound, Status(result));
    }

    [Fact]
    public async Task Artist_AnInvalidId_Answers400()
    {
        await using var db = NewContext();

        var result = await GetArtist("x1", ArtistWorld(), db);

        Assert.Equal(StatusCodes.Status400BadRequest, Status(result));
    }

    [Fact]
    public async Task Artist_AFailedArtistLookup_Answers502()
    {
        await using var db = NewContext();
        var deezer = ArtistWorld();
        deezer.ArtistFailure = new HttpRequestException("down");

        var result = await GetArtist("27", deezer, db);

        Assert.Equal(StatusCodes.Status502BadGateway, Status(result));
    }

    [Fact]
    public async Task Artist_ASwitchedOffProvider_Answers503()
    {
        await using var db = NewContext();

        var result = await CatalogEndpoints.GetArtist("27", ArtistWorld(), db, NullLogger<CatalogTrack>.Instance, default, new Registry(enabled: false));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Status(result));
    }
}
