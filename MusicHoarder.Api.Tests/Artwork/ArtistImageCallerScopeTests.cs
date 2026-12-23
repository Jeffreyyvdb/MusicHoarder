using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Endpoints;

namespace MusicHoarder.Api.Tests.Artwork;

/// <summary>Portraits are answered for the artists the caller has: own library, shared with them, or followed.</summary>
public class ArtistImageCallerScopeTests
{
    private const string OwnerOnly = "Owner Only Band";
    private const string Nobody = "Nobody Has This Band";
    private const string DemoBand = "Demo Band";

    [Fact]
    public async Task Portraits_cover_the_callers_library_shares_and_follows()
    {
        var world = await World.CreateAsync(cachedPortraits: false);
        var demo = TestCurrentUserAccessor.DemoUser;
        var member = TestCurrentUserAccessor.FriendUser;
        var names = $"{OwnerOnly}\n{Nobody}";
        var path = "/api/artists/images?names=" + Uri.EscapeDataString(names);

        Assert.Equal(StatusCodes.Status404NotFound, await world.StatusAsync(demo, Nobody));
        Assert.Equal(StatusCodes.Status404NotFound, await world.StatusAsync(demo, OwnerOnly));
        Assert.Equal("private, max-age=3600", await world.MissCacheControlAsync(demo, Nobody));
        Assert.Equal(await world.MissCacheControlAsync(demo, Nobody),
            await world.MissCacheControlAsync(demo, OwnerOnly));

        var missingETag = await world.BulkETagAsync(member, names);
        var negative = World.Portrait(OwnerOnly);
        negative.ImageUrl = null;
        await world.AddAsync(negative);
        Assert.Equal(missingETag, await world.BulkETagAsync(member, names));

        await world.CacheAsync(OwnerOnly);
        await world.AddAsync(World.Portrait(DemoBand));
        Assert.Equal(StatusCodes.Status404NotFound, await world.StatusAsync(demo, OwnerOnly));
        var answer = await world.SendAsync(member, path);
        Assert.Equal(StatusCodes.Status200OK, answer.Status);
        var images = answer.Body!.Value.GetProperty("images");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, images.GetProperty(Nobody).ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, images.GetProperty(OwnerOnly).ValueKind);
        Assert.Equal(missingETag, await world.BulkETagAsync(member, names));

        Assert.Equal(StatusCodes.Status302Found, await world.StatusAsync(TestCurrentUserAccessor.DemoUser, DemoBand));
        Assert.Equal(StatusCodes.Status302Found, await world.StatusAsync(TestCurrentUserAccessor.OwnerUser, OwnerOnly));

        await world.AddAsync(new FollowedArtist
        {
            OwnerUserId = TestUsers.SecondFriendId, DeezerArtistId = "1", Name = OwnerOnly,
            ArtistKey = "owner only band", FollowedAtUtc = DateTime.UtcNow,
        });
        var follower = new CurrentUser(TestUsers.SecondFriendId, "second@test.local", UserRole.Member, "Second");
        Assert.Equal(StatusCodes.Status302Found, await world.StatusAsync(follower, OwnerOnly));

        await world.AddAsync(new LibraryShareGrant
        {
            OwnerUserId = TestUsers.OwnerId, GranteeUserId = TestUsers.FriendId,
            Scope = ShareGrantScope.Library, CreatedAtUtc = DateTime.UtcNow,
        });
        Assert.Equal(StatusCodes.Status302Found, await world.StatusAsync(member, OwnerOnly));

        // The names just read for this share are held, and must not outlive it.
        await world.RevokeSharesAsync();
        Assert.Equal(StatusCodes.Status404NotFound, await world.StatusAsync(member, OwnerOnly));
    }

    [Fact]
    public async Task An_artist_added_to_the_library_gets_a_portrait_within_the_cache_lifetime()
    {
        var world = await World.CreateAsync(cachedPortraits: true);
        var member = TestCurrentUserAccessor.FriendUser;
        Assert.Equal(StatusCodes.Status404NotFound, await world.StatusAsync(member, OwnerOnly));

        await world.AddAsync(World.Song(TestUsers.FriendId, OwnerOnly));
        world.Clock.Advance(LibraryArtistNameCache.Lifetime);

        Assert.Equal(StatusCodes.Status302Found, await world.StatusAsync(member, OwnerOnly));
    }

    private sealed class World
    {
        private readonly DbContextOptions<MusicHoarderDbContext> _db = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        private readonly KnownArtistIndex _known = new();
        private readonly LibraryArtistNameCache _names;

        private World() => _names = new LibraryArtistNameCache(Clock);

        public ManualClock Clock { get; } = new();

        public static async Task<World> CreateAsync(bool cachedPortraits)
        {
            var world = new World();
            await world.AddAsync(Song(TestUsers.OwnerId, OwnerOnly), Song(TestUsers.DemoId, DemoBand));
            if (cachedPortraits)
                await world.AddAsync(Portrait(OwnerOnly), Portrait(DemoBand));
            // What the prefetch worker's sweep does: no user, every account's names.
            await using var db = new MusicHoarderDbContext(world._db);
            await world._known.RefreshAsync(db, CancellationToken.None);
            return world;
        }

        public async Task AddAsync(params object[] rows)
        {
            await using var db = new MusicHoarderDbContext(_db);
            db.AddRange(rows);
            await db.SaveChangesAsync();
        }

        public async Task RevokeSharesAsync()
        {
            await using var db = new MusicHoarderDbContext(_db);
            foreach (var grant in await db.LibraryShareGrants.IgnoreQueryFilters().ToListAsync())
                grant.RevokedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        public Task<RouteOutcome> SendAsync(CurrentUser caller, string path) =>
            RouteHarness.SendAsync(caller, "GET", path, Register);

        public async Task<int> StatusAsync(CurrentUser caller, string artist) =>
            (await SendAsync(caller, "/api/artists/image?name=" + Uri.EscapeDataString(artist))).Status;

        public async Task<string> MissCacheControlAsync(CurrentUser caller, string artist)
        {
            var services = new ServiceCollection();
            services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(caller));
            services.AddLogging();
            Register(services);
            await using var provider = services.BuildServiceProvider();
            var http = new DefaultHttpContext();
            await ArtistsEndpoints.GetArtistImage(artist, provider.GetRequiredService<IArtistImageService>(), http);
            return http.Response.Headers.CacheControl.ToString();
        }

        public async Task CacheAsync(string name)
        {
            await using var db = new MusicHoarderDbContext(_db);
            var row = await db.ArtistImages.SingleAsync(a => a.DisplayName == name);
            row.ImageUrl = Portrait(name).ImageUrl;
            await db.SaveChangesAsync();
        }

        public async Task<string> BulkETagAsync(CurrentUser caller, string names)
        {
            var services = new ServiceCollection();
            services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(caller));
            services.AddLogging();
            Register(services);
            await using var provider = services.BuildServiceProvider();
            var http = new DefaultHttpContext();
            await ArtistsEndpoints.GetArtistImages(names, provider.GetRequiredService<IArtistImageService>(), http, default);
            return http.Response.Headers.ETag.ToString();
        }

        private void Register(IServiceCollection services)
        {
            services.AddSingleton<IOptions<MusicEnricherOptions>>(Microsoft.Extensions.Options.Options.Create(
                new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }));
            services.AddTransient(sp => new MusicHoarderDbContext(_db, sp.GetRequiredService<ICurrentUserAccessor>()));
            services.AddSingleton<IKnownArtistIndex>(_known);
            services.AddSingleton<IArtistImagePrefetcher, ArtistImagePrefetcher>();
            services.AddSingleton<IProviderRegistry>(new StaticProviderRegistry()
                .Register(ProviderModuleIds.ArtistImageDeezer, ProviderCategory.ArtistImage, 100, true));
            services.AddSingleton<ISharedLibraryGrantResolver, SharedLibraryGrantResolver>();
            services.AddTransient<ILibraryScopeResolver, LibraryScopeResolver>();
            services.AddSingleton(_names);
            services.AddTransient<ICallerArtistNames, CallerArtistNames>();
            services.AddTransient<IArtistImageService, ArtistImageService>();
        }

        public static ArtistImage Portrait(string name) => new()
        {
            NormalizedName = MusicHoarder.Api.Matching.TitleNormalizer.NormalizeForDedup(name),
            DisplayName = name,
            ImageUrl = "https://cdn.example/portrait.jpg",
            Source = "deezer",
            FetchedAtUtc = DateTime.UtcNow,
        };

        public static SongMetadata Song(Guid owner, string artist) => new()
        {
            OwnerUserId = owner,
            Artist = artist,
            AlbumArtist = artist,
            Album = "Album",
            LibraryBuildStatus = LibraryBuildStatus.Done,
            SourcePath = $"/source/{artist}.mp3",
            FileName = "a.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
        };
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
