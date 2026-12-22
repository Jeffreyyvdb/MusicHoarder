using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Endpoints;

public class WishlistEndpointsTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    [Fact]
    public async Task AddWishlistSource_MapsSpotifyAndValidationExceptions()
    {
        await using var db = CreateDbContext();
        var request = new AddWishlistSourceRequest(Type: "LikedSongs", SourceType: null, PlaylistId: null, DeezerPlaylistId: null, AutoSync: false);

        var notConnected = await RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "POST",
            "/api/wishlist/sources",
            services =>
            {
                services.AddSingleton(db);
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()));
                services.AddSingleton<IWishlistService>(new ThrowingWishlistService(() => new SpotifyNotConnectedException()));
            },
            body: request);

        Assert.Equal(StatusCodes.Status401Unauthorized, notConnected.Status);
        Assert.Equal("spotify_not_connected", notConnected.Error);

        var rateLimited = await RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "POST",
            "/api/wishlist/sources",
            services =>
            {
                services.AddSingleton(db);
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()));
                services.AddSingleton<IWishlistService>(new ThrowingWishlistService(() => new SpotifyRateLimitException("rate limited")));
            },
            body: request);

        Assert.Equal(StatusCodes.Status429TooManyRequests, rateLimited.Status);
        Assert.Equal("rate_limit_exceeded", rateLimited.Error);

        var invalid = await RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "POST",
            "/api/wishlist/sources",
            services =>
            {
                services.AddSingleton(db);
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()));
                services.AddSingleton<IWishlistService>(new ThrowingWishlistService(() => new InvalidOperationException("Playlist not found.")));
            },
            body: request);

        Assert.Equal(StatusCodes.Status400BadRequest, invalid.Status);
        Assert.Equal("Playlist not found.", invalid.Text("message"));
    }

    [Fact]
    public async Task AddWishlistSource_AllowsNonOwnerMemberToReachHandlerForNonSpotifySource()
    {
        await using var db = CreateDbContext();
        var member = new CurrentUser(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", CapabilityDefaults.All);
        var request = new AddWishlistSourceRequest(Type: null, SourceType: "DeezerPlaylist", PlaylistId: null, DeezerPlaylistId: "12345", AutoSync: false);
        var called = false;

        var response = await RouteHarness.SendAsync(
            member,
            "POST",
            "/api/wishlist/sources",
            services =>
            {
                services.AddSingleton(db);
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StorageMode = StorageMode.Hosted }));
                services.AddSingleton<IWishlistService>(new ThrowingWishlistService(() =>
                {
                    called = true;
                    return new InvalidOperationException("Deezer playlist not found.");
                }));
            },
            body: request);

        Assert.True(called);
        Assert.Equal(StatusCodes.Status400BadRequest, response.Status);
        Assert.Equal("Deezer playlist not found.", response.Text("message"));
    }

    [Fact]
    public void A_member_cannot_tell_a_reused_song_from_a_downloaded_one()
    {
        WishlistItemDto Row(string? provider, string? fallback) => new WishlistItemDto(
            1, "sp", null, "Title", "Artist", "Album", "ISRC", 180_000, null, null, nameof(WishlistItemStatus.Downloaded),
            provider, "/downloads/a.flac", 5, 1, null, null, fallback, "Matched", "Done", default, default,
            nameof(WishlistItemOrigin.UserRequested)).WithoutHostDetails();

        Assert.Equal(Row(null, null), Row("yt-dlp", "spotiflac"));
    }

    [Fact]
    public async Task GetWishlist_ReturnsFullFailedCount_WhenTotalExceedsLimit()
    {
        await using var db = CreateDbContext();
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        // Seed 225 user-requested items: 213 Pending, 7 Failed (spread past offset 200),
        // 5 NotFound (spread past offset 200), plus 3 Failed AlbumCompletion rows that must be excluded.
        for (var i = 0; i < 225; i++)
        {
            var status = i switch
            {
                < 2 => WishlistItemStatus.Failed,
                >= 205 and < 210 => WishlistItemStatus.Failed,
                >= 210 and < 215 => WishlistItemStatus.NotFound,
                _ => WishlistItemStatus.Pending,
            };

            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Owner,
                SpotifyTrackId = $"sp-user-{i}",
                Title = $"Track {i}",
                Artist = $"Artist {i}",
                DurationMs = 180_000,
                Status = status,
                Origin = WishlistItemOrigin.UserRequested,
                SpotifyAddedAtUtc = now.AddMinutes(-i),
                CreatedAtUtc = now.AddMinutes(-i),
                UpdatedAtUtc = now.AddMinutes(-i),
            });
        }

        for (var i = 0; i < 3; i++)
        {
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Owner,
                SpotifyTrackId = $"sp-fill-{i}",
                Title = $"Fill {i}",
                Artist = $"Artist {i}",
                DurationMs = 180_000,
                Status = WishlistItemStatus.Failed,
                Origin = WishlistItemOrigin.AlbumCompletion,
                CreatedAtUtc = now.AddMinutes(-i),
                UpdatedAtUtc = now.AddMinutes(-i),
            });
        }

        await db.SaveChangesAsync();

        var page1 = await RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "GET",
            "/api/wishlist?offset=0&limit=200&source=user",
            services => services.AddSingleton(db));

        Assert.Equal(StatusCodes.Status200OK, page1.Status);
        Assert.NotNull(page1.Body);
        var body = page1.Body.Value;
        Assert.Equal(225, body.GetProperty("total").GetInt32());
        Assert.Equal(200, body.GetProperty("items").GetArrayLength());
        Assert.Equal(12, body.GetProperty("failedCount").GetInt32());

        // Second page returns the remaining 25 items and still reports the full failedCount.
        var page2 = await RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "GET",
            "/api/wishlist?offset=200&limit=200&source=user",
            services => services.AddSingleton(db));

        Assert.Equal(StatusCodes.Status200OK, page2.Status);
        Assert.NotNull(page2.Body);
        var page2Body = page2.Body.Value;
        Assert.Equal(225, page2Body.GetProperty("total").GetInt32());
        Assert.Equal(25, page2Body.GetProperty("items").GetArrayLength());
        Assert.Equal(12, page2Body.GetProperty("failedCount").GetInt32());

        // When filtering by a specific status, failedCount is 0.
        var filtered = await RouteHarness.SendAsync(
            TestCurrentUserAccessor.OwnerUser,
            "GET",
            "/api/wishlist?status=Failed&offset=0&limit=200&source=user",
            services => services.AddSingleton(db));

        Assert.Equal(StatusCodes.Status200OK, filtered.Status);
        Assert.NotNull(filtered.Body);
        var filteredBody = filtered.Body.Value;
        Assert.Equal(7, filteredBody.GetProperty("total").GetInt32());
        Assert.Equal(0, filteredBody.GetProperty("failedCount").GetInt32());
    }

    private static MusicHoarderDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private sealed class ThrowingWishlistService(Func<Exception> exceptionFactory) : IWishlistService
    {
        public Task<WishlistSyncResult> AddSourceAsync(
            Guid ownerId, WishlistSourceType type, string? playlistId, bool autoSync, CancellationToken ct) =>
            throw exceptionFactory();

        public Task<WishlistSource> CreateOrUpdateSourceAsync(
            Guid ownerId, WishlistSourceType type, string? playlistId, bool autoSync, CancellationToken ct) =>
            throw exceptionFactory();

        public Task<WishlistSyncResult> SyncSourceAsync(
            Guid ownerId, WishlistSource source, CancellationToken ct, int? maxPages = null,
            Func<int, CancellationToken, Task>? onBatchPersisted = null) =>
            throw exceptionFactory();
    }
}
