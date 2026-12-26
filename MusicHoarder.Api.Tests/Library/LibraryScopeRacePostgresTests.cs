using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// What a caller may read can change while their list is being built. That one list may still show
/// the old scope, but nothing kept from it, neither the stored body nor the tag the client holds,
/// may answer the next request.
/// </summary>
public class LibraryScopeRacePostgresTests
{
    private static readonly CurrentUser Owner = TestCurrentUserAccessor.OwnerUser;
    private static readonly CurrentUser Friend = TestCurrentUserAccessor.FriendUser;

    [PostgresFact]
    public Task Revoking_one_of_two_grants() => TheNextRequestShows(
        "UPDATE \"LibraryShareGrants\" SET \"RevokedAtUtc\" = now() WHERE \"ArtistKey\" = 'second'");

    [PostgresFact]
    public Task Adding_a_grant_beside_another() => TheNextRequestShows(
        $"""
        INSERT INTO "LibraryShareGrants" ("OwnerUserId", "GranteeUserId", "Scope", "ArtistKey", "CreatedAtUtc")
        VALUES ('{Owner.Id}', '{Friend.Id}', {(int)ShareGrantScope.Artist}, 'third', now())
        """);

    [PostgresFact]
    public Task Changing_what_a_grant_covers() => TheNextRequestShows(
        "UPDATE \"LibraryShareGrants\" SET \"ArtistKey\" = 'third' WHERE \"ArtistKey\" = 'second'");

    [PostgresFact]
    public Task Renaming_the_account_that_shares() => TheNextRequestShows(
        $"UPDATE \"Users\" SET \"DisplayName\" = 'New name' WHERE \"Id\" = '{Owner.Id}'",
        // The album cards do not name who shares them.
        lists: ["/songs"]);

    // The stamp names the grants in the order they are resolved, so an order that depends on how
    // Postgres reads the table would send an unchanged list again.
    [PostgresFact]
    public async Task Grants_resolve_in_one_order_wherever_their_rows_are_kept()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var db = database.NewContextFor(Friend);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "LibraryShareGrants" ("Id", "OwnerUserId", "GranteeUserId", "Scope", "ArtistKey", "CreatedAtUtc")
            VALUES (-1, {Owner.Id}, {Friend.Id}, {(int)ShareGrantScope.Artist}, 'third', now())
            """);

        var scope = await TestLibraryScope.For(Friend).ResolveAsync(db, default);

        Assert.Equal(["third", "first", "second"], Assert.Single(scope.Grants).Keys.Select(k => k.ArtistKey));
    }

    private static async Task TheNextRequestShows(string write, string[]? lists = null)
    {
        foreach (var list in lists ?? ["/songs", "/api/albums"])
        {
            await using var database = await PostgresTestDatabase.CreateAsync();
            await SeedAsync(database);
            var bodies = new LibraryListBodyCache();

            // The write commits right after this request resolved what its caller may read.
            var raced = await GetAsync(database, list, bodies, onceScopeIsResolved: async () =>
            {
                await using var db = database.NewContext();
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(write));
            });
            Assert.Equal(200, raced.Status);
            Assert.NotNull(raced.Etag);

            var current = await GetAsync(database, list, new LibraryListBodyCache());
            Assert.NotEqual(current.Body, raced.Body);

            // Without a tag first: the kept body is still the raced one, which this request replaces.
            var withoutTheTag = await GetAsync(database, list, bodies);
            Assert.Equal((200, current.Body), (withoutTheTag.Status, withoutTheTag.Body));
            var withTheTag = await GetAsync(database, list, bodies, ifNoneMatch: raced.Etag);
            Assert.Equal((200, current.Body), (withTheTag.Status, withTheTag.Body));

            var unchanged = await GetAsync(database, list, bodies, ifNoneMatch: withTheTag.Etag);
            Assert.Equal(304, unchanged.Status);
        }
    }

    private sealed record Answer(int Status, string? Etag, string Body);

    /// <summary>One request, with its own context and scope resolver as the container gives each request.</summary>
    private static async Task<Answer> GetAsync(
        PostgresTestDatabase database, string path, LibraryListBodyCache bodies,
        string? ifNoneMatch = null, Func<Task>? onceScopeIsResolved = null)
    {
        await using var db = database.NewContextFor(Friend);
        var enricher = Microsoft.Extensions.Options.Options.Create(
            new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" });
        var sync = Microsoft.Extensions.Options.Options.Create(new SyncOptions());
        var caller = new TestCurrentUserAccessor(Friend);
        var scopes = new PausingScopeResolver(TestLibraryScope.For(Friend), onceScopeIsResolved);

        await using var services = new ServiceCollection().AddLogging().AddOptions()
            .AddSingleton<ICurrentUserAccessor>(caller)
            .AddSingleton(bodies)
            .AddSingleton<ILibraryChangeStamp>(new LibraryChangeStamp(
                db, caller, scopes, enricher, sync, NullLogger<LibraryChangeStamp>.Instance))
            .BuildServiceProvider();
        using var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = path;
        http.Request.Headers.IfNoneMatch = ifNoneMatch;
        http.Response.Body = body;

        var result = await new LibraryConditionalGetFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http),
            async _ => path == "/songs"
                ? await SongsEndpoints.ListSongs(db, scopes, enricher, sync, default, http: http)
                : await AlbumsEndpoints.ListAlbums(db, scopes, default, http: http));
        await Assert.IsAssignableFrom<IResult>(result).ExecuteAsync(http);

        return new Answer(http.Response.StatusCode, http.Response.Headers.ETag, Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>The real resolver, which lets something else happen once the scope has been read.</summary>
    private sealed class PausingScopeResolver(ILibraryScopeResolver inner, Func<Task>? onceResolved) : ILibraryScopeResolver
    {
        private Func<Task>? _onceResolved = onceResolved;

        public async Task<ILibraryScope> ResolveAsync(MusicHoarderDbContext db, CancellationToken ct)
        {
            var scope = await inner.ResolveAsync(db, ct);
            if (Interlocked.Exchange(ref _onceResolved, null) is { } now)
                await now();
            return scope;
        }

        public Task<(SongMetadata Song, LibrarySlice Slice)?> ResolveSongAsync(
            MusicHoarderDbContext db, int songId, CancellationToken ct) => inner.ResolveSongAsync(db, songId, ct);

        public Task<(SongMediaRef Song, LibrarySlice Slice)?> ResolveSongMediaAsync(
            MusicHoarderDbContext db, int songId, CancellationToken ct) => inner.ResolveSongMediaAsync(db, songId, ct);

        public Task<LibrarySlice?> ResolveSongSliceAsync(
            MusicHoarderDbContext db, int songId, CancellationToken ct) => inner.ResolveSongSliceAsync(db, songId, ct);

        public Task<(SongPlayRef Song, LibrarySlice Slice)?> ResolveSongForPlayAsync(
            MusicHoarderDbContext db, int songId, CancellationToken ct) => inner.ResolveSongForPlayAsync(db, songId, ct);

        public Task<(SongScrobbleRef Song, LibrarySlice Slice)?> ResolveSongForScrobbleAsync(
            MusicHoarderDbContext db, int songId, CancellationToken ct) => inner.ResolveSongForScrobbleAsync(db, songId, ct);
    }

    /// <summary>Three artists of the owner's, two of them shared with the friend by a grant each.</summary>
    private static async Task SeedAsync(PostgresTestDatabase database)
    {
        await using var db = database.NewContext();
        db.Users.Add(new User
        {
            Id = Friend.Id,
            Email = Friend.Email,
            EmailNormalized = User.Normalize(Friend.Email),
            DisplayName = "Friend",
            Role = UserRole.Member,
            CreatedAtUtc = DateTime.UtcNow,
        });
        foreach (var artist in new[] { "First", "Second", "Third" })
        {
            db.Songs.Add(new SongMetadata
            {
                OwnerUserId = Owner.Id,
                SourcePath = $"/source/{artist}.flac",
                FileName = $"{artist}.flac",
                Extension = ".flac",
                FileSizeBytes = 1,
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                Artist = artist,
                AlbumArtist = artist,
                Album = $"{artist} album",
                Title = $"{artist} song",
                LibraryBuildStatus = LibraryBuildStatus.Done,
                DestinationPath = $"/dest/{artist}.flac",
            });
        }
        foreach (var artistKey in new[] { "first", "second" })
        {
            db.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = Owner.Id,
                GranteeUserId = Friend.Id,
                Scope = ShareGrantScope.Artist,
                ArtistKey = artistKey,
                CreatedAtUtc = DateTime.UtcNow,
            });
        }
        await db.SaveChangesAsync();
    }
}
