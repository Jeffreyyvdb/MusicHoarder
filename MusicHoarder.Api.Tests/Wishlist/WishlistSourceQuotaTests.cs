using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Deezer;
using MusicHoarder.Api.Tests.Discover;
using MusicHoarder.Api.Tests.Endpoints;
using MusicHoarder.Api.Tests.Import;
using MusicHoarder.Api.Tests.Spotify;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Wishlist;

/// <summary>
/// Every auto-synced source is read again by the one sync loop all accounts share, so an account has a
/// limit on how many it can add.
/// </summary>
public sealed class WishlistSourceQuotaTests
{
    private const int SourceLimit = 100;

    [Fact]
    public async Task A_member_at_the_source_limit_can_update_but_cannot_add_a_playlist()
    {
        var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var member = new CurrentUser(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", Capability.DownloadMusic);
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { StorageMode = StorageMode.Hosted });
        MusicHoarderDbContext NewDb() => new(dbOptions, new TestCurrentUserAccessor(member));
        await using (var seed = NewDb())
        {
            seed.Users.Add(new User
            {
                Id = member.Id, Email = member.Email, EmailNormalized = User.Normalize(member.Email),
                Role = UserRole.Member, Capabilities = Capability.DownloadMusic, CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        Task<RouteOutcome> AddAsync(int i, bool autoSync = true) => RouteHarness.SendAsync(member, "POST", "/api/wishlist/sources", services =>
            {
                services.AddSingleton(options);
                services.AddSingleton(new JobManager());
                services.AddScoped(_ => NewDb());
                services.AddScoped<IWishlistService>(sp => new WishlistService(
                    sp.GetRequiredService<MusicHoarderDbContext>(),
                    DispatchProxy.Create<ISpotifyApiService, InertServices.ThrowingProxy>(),
                    new FakeDeezerCatalogService(), new FakeSpotifyPlaylistArchive(), new FakeSpotifyIsrcResolver(),
                    new FakeYouTubePlaylistReader(), new FakeYouTubeMetadataResolver(), options,
                    NullLogger<WishlistService>.Instance));
            }, new AddWishlistSourceRequest(null, "DeezerPlaylist", null, $"{900000 + i}", AutoSync: autoSync));

        // A disabled source still occupies a slot because it can be switched to auto-sync later.
        Assert.Equal(StatusCodes.Status202Accepted, (await AddAsync(0, autoSync: false)).Status);
        for (var i = 1; i < SourceLimit; i++)
            Assert.Equal(StatusCodes.Status202Accepted, (await AddAsync(i)).Status);

        var refused = await AddAsync(SourceLimit);
        Assert.Equal(StatusCodes.Status409Conflict, refused.Status);
        Assert.Equal("source_quota_exceeded", refused.ErrorCode);
        Assert.Equal(SourceLimit, refused.Body!.Value.GetProperty("limit").GetInt32());
        Assert.Equal(SourceLimit, refused.Body.Value.GetProperty("used").GetInt32());

        // Adding an existing source is an update and may enable its auto-sync at the limit.
        Assert.Equal(StatusCodes.Status202Accepted, (await AddAsync(0)).Status);

        await using var db = NewDb();
        var sources = await db.WishlistSources.IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == member.Id).ToListAsync();
        Assert.Equal(SourceLimit, sources.Count);
        Assert.All(sources, source => Assert.True(source.AutoSync));
        Assert.Empty(await db.WishlistItems.IgnoreQueryFilters().Where(w => w.OwnerUserId == member.Id).ToListAsync());
    }
}
