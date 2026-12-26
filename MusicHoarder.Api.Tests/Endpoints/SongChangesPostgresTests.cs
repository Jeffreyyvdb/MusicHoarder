using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;
using Npgsql;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// <c>GET /songs/changes</c> through the mapped routes and the real change stamp: whatever is
/// written, a client that applies the changes it is sent holds, byte for byte and in order, the list
/// a server without any memory sends whole.
/// </summary>
public class SongChangesPostgresTests
{
    private static readonly CurrentUser Owner = TestCurrentUserAccessor.OwnerUser;
    private static readonly CurrentUser Friend = TestCurrentUserAccessor.FriendUser;

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_list_held_plus_the_changes_is_the_whole_list_whatever_is_written(int seed)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var app = NewApp(database);
        var random = new Random(seed);
        var writes = new Writes(database, random);
        // Two tabs per account that refresh at different times, so they name different lists.
        Client[] clients = [new(app, Owner), new(app, Owner), new(app, Friend), new(app, Friend)];

        var (changes, whole) = (0, 0);
        for (var step = 0; step < 220; step++)
        {
            var wrote = await writes.NextAsync();
            for (var i = 0; i < clients.Length; i++)
            {
                if (random.Next(i % 2 == 0 ? 2 : 9) != 0)
                    continue;
                if (random.Next(25) == 0)
                    clients[i] = new Client(app, clients[i].User);
                if ((await clients[i].RefreshAsync()).TryGetProperty("at", out _))
                    changes++;
                else
                    whole++;
                await clients[i].AssertHoldsTheWholeListAsync($"seed {seed}, step {step}: {wrote}");
            }
        }

        // The point of it all: these really were changes, not whole lists every time.
        Assert.True(changes > whole, $"{changes} answers were changes, {whole} were whole lists");
    }

    // Every column the list reads, one by one: the random run may not reach a given one.
    [PostgresFact]
    public async Task Every_column_reaches_a_client_that_only_asks_for_changes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var app = NewApp(database);
        Client[] clients = [new(app, Owner), new(app, Friend)];
        await using var db = database.NewContext();
        foreach (var client in clients)
            await client.RefreshAsync();

        foreach (var (table, column, type) in Writes.Columns(db))
        {
            var write = $"UPDATE \"{table}\" SET \"{column}\" = {RowVersionTests.Different(column, type)} WHERE \"Id\" = (SELECT min(\"Id\") FROM \"{table}\")";
            await db.Database.ExecuteSqlRawAsync(write);
            foreach (var client in clients)
            {
                await client.RefreshAsync();
                await client.AssertHoldsTheWholeListAsync(write);
            }
        }
    }

    [PostgresFact]
    public async Task Writes_and_refreshes_at_the_same_time_leave_every_client_right_once_they_stop()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var app = NewApp(database);
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            var writes = new Writes(database, new Random(7));
            while (!stop.IsCancellationRequested)
                await writes.NextAsync();
        });
        var refreshing = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            var held = new List<Client>();
            for (var round = 0; round < 40; round++)
            {
                // Clients that start now, beside others that do: they get the same ETag for lists
                // read at different moments.
                if (round % 5 == 0)
                    held.Add(new Client(app, i % 2 == 0 ? Owner : Friend));
                foreach (var client in held)
                    await client.RefreshAsync();
            }
            return held;
        })).ToList();
        var clients = (await Task.WhenAll(refreshing)).SelectMany(c => c).ToList();
        await stop.CancelAsync();
        await writer;

        foreach (var client in clients)
        {
            await client.RefreshAsync();
            await client.AssertHoldsTheWholeListAsync("after concurrent writes");
        }
    }

    // One ETag, two different lists: the second was read after a write that landed behind its stamp.
    // Without the body cache (as when the cache evicts between two requests that share a stamp),
    // both requests run ListSongs for the same ETag instead of coalescing on one render.
    [PostgresFact]
    public async Task An_etag_that_went_out_with_two_different_lists_is_answered_whole()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        var pause = new Pause();
        await using var app = NewApp(database, pause, withBodyCache: false);
        var early = new Client(app, Owner);
        var late = new Client(app, Owner);

        pause.OnceScopeIsResolved = async () =>
        {
            await early.RefreshAsync();
            await ExecuteAsync(database, "UPDATE \"Songs\" SET \"Title\" = 'B' WHERE \"SourcePath\" = '/source/1.flac'");
        };
        await late.RefreshAsync();
        Assert.Equal(early.Tag, late.Tag);
        await ExecuteAsync(database, "UPDATE \"Songs\" SET \"Title\" = 'Title 1' WHERE \"SourcePath\" = '/source/1.flac'");

        foreach (var client in new[] { late, early })
        {
            await client.RefreshAsync();
            Assert.Equal(0, client.Changes);
            await client.AssertHoldsTheWholeListAsync("one etag, two lists");
        }
    }

    [PostgresFact]
    public async Task One_play_is_one_row_and_nothing_written_is_none()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var app = NewApp(database);
        var client = new Client(app, Owner);
        await client.RefreshAsync();

        var unchanged = await client.RefreshAsync();
        Assert.Equal(0, unchanged.GetProperty("songs").GetArrayLength());

        await ExecuteAsync(database, "UPDATE \"Songs\" SET \"PlayCount\" = \"PlayCount\" + 1 WHERE \"SourcePath\" = '/source/3.flac'");
        var played = await client.RefreshAsync();
        Assert.Equal(1, played.GetProperty("songs").GetArrayLength());
        Assert.Equal(1, played.GetProperty("at").GetArrayLength());
        Assert.Equal(0, played.GetProperty("removed").GetArrayLength());
        Assert.False(played.TryGetProperty("grantors", out _));
        await client.AssertHoldsTheWholeListAsync("a play");
    }

    [PostgresFact]
    public async Task A_list_this_server_or_this_account_does_not_know_is_answered_whole()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var app = NewApp(database);
        var owner = new Client(app, Owner);
        await owner.RefreshAsync();
        await ExecuteAsync(database, "UPDATE \"Songs\" SET \"PlayCount\" = 5 WHERE \"SourcePath\" = '/source/3.flac'");

        // The tab was signed in as someone else, and kept the tag.
        var other = new Client(app, Friend) { Tag = owner.Tag };
        await other.RefreshAsync();
        Assert.Equal((0, 1), (other.Changes, other.Whole));
        await other.AssertHoldsTheWholeListAsync("another account's tag");

        await using var restarted = NewApp(database);
        var survivor = new Client(restarted, Owner) { Tag = owner.Tag };
        await survivor.RefreshAsync();
        Assert.Equal((0, 1), (survivor.Changes, survivor.Whole));
        await survivor.AssertHoldsTheWholeListAsync("a restart");

        // And it goes on from there.
        await ExecuteAsync(database, "UPDATE \"Songs\" SET \"PlayCount\" = 6 WHERE \"SourcePath\" = '/source/3.flac'");
        await survivor.RefreshAsync();
        Assert.Equal(1, survivor.Changes);
        await survivor.AssertHoldsTheWholeListAsync("after the restart");
    }

    [PostgresFact]
    public async Task More_changes_than_half_the_list_are_answered_whole()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(database);
        await using var app = NewApp(database);
        var client = new Client(app, Owner);
        await client.RefreshAsync();

        await ExecuteAsync(database, "UPDATE \"Songs\" SET \"PlayCount\" = \"PlayCount\" + 1");
        await client.RefreshAsync();

        Assert.Equal((0, 2), (client.Changes, client.Whole));
        await client.AssertHoldsTheWholeListAsync("everything changed");
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    /// <summary>A browser tab: the list it holds, and the only two requests it makes.</summary>
    private sealed class Client(WebApplication app, CurrentUser user)
    {
        private List<(int Id, string Json)> _rows = [];
        private string _grantors = "";

        public CurrentUser User => user;
        public string? Tag { get; set; }
        /// <summary>Answers that were a change to the list held, and ones that were a list.</summary>
        public int Changes { get; private set; }
        public int Whole { get; private set; }

        public async Task<JsonElement> RefreshAsync()
        {
            var (body, etag) = Tag is null
                ? await GetAsync(app, user, "/songs", "?includeDeleted=false")
                : await GetAsync(app, user, "/songs/changes", $"?since={Uri.EscapeDataString(Tag)}");
            Tag = etag ?? (body.TryGetProperty("etag", out var tag) ? tag.GetString() : null);
            if (body.TryGetProperty("grantors", out var grantors))
                _grantors = grantors.GetRawText();

            var songs = Rows(body);
            if (body.TryGetProperty("at", out var at))
            {
                Changes++;
                var gone = body.GetProperty("removed").EnumerateArray().Select(id => id.GetInt32())
                    .Concat(songs.Select(s => s.Id)).ToHashSet();
                _rows = [.. _rows.Where(r => !gone.Contains(r.Id))];
                foreach (var (index, song) in at.EnumerateArray().Zip(songs))
                    _rows.Insert(index.GetInt32(), song);
            }
            else
            {
                Whole++;
                _rows = songs;
            }
            Assert.Equal(body.GetProperty("count").GetInt32(), _rows.Count);
            if (body.TryGetProperty("check", out var check))
                Assert.Equal(_rows.Aggregate(0, (sum, row) => unchecked((sum * 31) + row.Id)), check.GetInt32());
            return body;
        }

        public async Task AssertHoldsTheWholeListAsync(string after)
        {
            var list = await WholeListAsync(app, user);
            var expected = Rows(list);
            Assert.True(expected.SequenceEqual(_rows), $"{user.Email} holds a different list after {after}");
            Assert.True(list.GetProperty("grantors").GetRawText() == _grantors, $"{user.Email} holds other grantors after {after}");
        }

        private static List<(int Id, string Json)> Rows(JsonElement body) =>
            [.. body.GetProperty("songs").EnumerateArray().Select(s => (s.GetProperty("id").GetInt32(), s.GetRawText()))];
    }

    /// <summary>Random writes to everything the list is made from.</summary>
    private sealed class Writes(PostgresTestDatabase database, Random random)
    {
        private List<(string Table, string Column, string Type)>? _columns;
        private int _added;

        public static List<(string Table, string Column, string Type)> Columns(MusicHoarderDbContext db)
        {
            Type[] read = [typeof(SongMetadata), typeof(SongMusicVideo), typeof(WishlistSource), typeof(WishlistItem), typeof(UserSongState)];
            return [.. read.Select(t => db.Model.FindEntityType(t)!).SelectMany(entity =>
            {
                var table = StoreObjectIdentifier.Create(entity, StoreObjectType.Table)!.Value;
                return entity.GetProperties().Where(p => !p.IsKey() && !p.IsForeignKey())
                    .Select(p => (table.Name, p.GetColumnName(table)!, p.GetColumnType()));
            })];
        }

        public async Task<string> NextAsync()
        {
            await using var db = database.NewContext();
            _columns ??= Columns(db);
            var write = Next();
            try
            {
                await db.Database.ExecuteSqlRawAsync(write);
            }
            // A text that was made longer too often no longer fits its column.
            catch (PostgresException e) when (e.SqlState.StartsWith("23", StringComparison.Ordinal)
                || e.SqlState == PostgresErrorCodes.StringDataRightTruncation)
            {
                write += " (refused by a constraint)";
            }
            return write;
        }

        private string Next()
        {
            const string anySong = "(SELECT \"Id\" FROM \"Songs\" ORDER BY random() LIMIT 1)";
            var friend = Friend.Id;
            switch (random.Next(14))
            {
                case 0 or 1 or 2 or 3:
                    var (table, column, type) = _columns![random.Next(_columns.Count)];
                    return $"UPDATE \"{table}\" SET \"{column}\" = {RowVersionTests.Different(column, type)} WHERE \"Id\" = (SELECT \"Id\" FROM \"{table}\" ORDER BY random() LIMIT 1)";
                case 4:
                    return $"UPDATE \"Songs\" SET \"PlayCount\" = \"PlayCount\" + 1, \"LastPlayedAtUtc\" = now() WHERE \"Id\" = {anySong}";
                case 5:
                    return $"UPDATE \"Songs\" SET \"LikedAtUtc\" = CASE WHEN \"LikedAtUtc\" IS NULL THEN now() END WHERE \"Id\" = {anySong}";
                case 6:
                    // Moves in the list, and back to a name it has had before.
                    return $"UPDATE \"Songs\" SET \"Artist\" = 'Artist {random.Next(5)}' WHERE \"Id\" = {anySong}";
                case 7:
                    return $"UPDATE \"Songs\" SET \"DeletedAtUtc\" = CASE WHEN \"DeletedAtUtc\" IS NULL THEN now() END WHERE \"Id\" = {anySong}";
                case 8:
                    return InsertSong(100 + ++_added, $"Artist {random.Next(5)}");
                case 9:
                    return $"DELETE FROM \"Songs\" WHERE \"Id\" = {anySong}";
                case 10:
                    return $"""
                        INSERT INTO "UserSongStates" ("UserId", "SongId", "PlayCount", "LikedAtUtc")
                        VALUES ('{friend}', {anySong}, 1, now())
                        ON CONFLICT ("UserId", "SongId") DO UPDATE SET "PlayCount" = "UserSongStates"."PlayCount" + 1, "LikedAtUtc" = NULL
                        """;
                case 11:
                    return $"""
                        INSERT INTO "LibraryShareGrants" ("OwnerUserId", "GranteeUserId", "Scope", "ArtistKey", "CreatedAtUtc")
                        VALUES ('{Owner.Id}', '{friend}', {(int)ShareGrantScope.Artist}, 'artist {random.Next(5)}', now())
                        """;
                case 12:
                    return "UPDATE \"LibraryShareGrants\" SET \"RevokedAtUtc\" = CASE WHEN \"RevokedAtUtc\" IS NULL THEN now() END WHERE \"Id\" = (SELECT \"Id\" FROM \"LibraryShareGrants\" ORDER BY random() LIMIT 1)";
                default:
                    return $"UPDATE \"Users\" SET \"DisplayName\" = 'Owner {random.Next(3)}' WHERE \"Id\" = '{Owner.Id}'";
            }
        }
    }

    private static string InsertSong(int number, string artist) =>
        $"""
        INSERT INTO "Songs" SELECT (jsonb_populate_record(s, jsonb_build_object(
            'Id', nextval(pg_get_serial_sequence('"Songs"', 'Id')),
            'SourcePath', '/source/new-{number}.flac', 'FileName', 'new-{number}.flac', 'Artist', '{artist}',
            'DestinationPath', '/dest/new-{number}.flac'))).*
        FROM "Songs" s ORDER BY s."Id" LIMIT 1
        """;

    private static async Task ExecuteAsync(PostgresTestDatabase database, string sql)
    {
        await using var db = database.NewContext();
        Assert.NotEqual(0, await db.Database.ExecuteSqlRawAsync(sql));
    }

    /// <summary>Something that happens once, after a request resolved what its caller may read.</summary>
    private sealed class Pause
    {
        private Func<Task>? _once;
        public Func<Task>? OnceScopeIsResolved { set => _once = value; }
        public Func<Task>? Take() => Interlocked.Exchange(ref _once, null);
    }

    private sealed class PausingScopeResolver(LibraryScopeResolver inner, Pause pause) : ILibraryScopeResolver
    {
        public async Task<ILibraryScope> ResolveAsync(MusicHoarderDbContext db, CancellationToken ct)
        {
            // Once for the stamp and once for the list: the second time the stamp has been read.
            var scope = await inner.ResolveAsync(db, ct);
            if (_resolved++ == 1 && pause.Take() is { } now)
                await now();
            return scope;
        }

        private int _resolved;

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

    /// <summary>Who the request is from; set before its services are made.</summary>
    private static readonly AsyncLocal<CurrentUser> Caller = new();

    private static WebApplication NewApp(PostgresTestDatabase database, Pause? pause = null, bool withBodyCache = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/source",
            ["MusicEnricher:DestinationDirectory"] = "/dest",
        });
        builder.Services.AddMusicHoarderServices();
        if (!withBodyCache)
        {
            for (var i = builder.Services.Count - 1; i >= 0; i--)
            {
                if (builder.Services[i].ServiceType == typeof(LibraryListBodyCache))
                    builder.Services.RemoveAt(i);
            }
        }
        builder.Services.AddScoped<ICurrentUserAccessor>(_ => new TestCurrentUserAccessor(Caller.Value));
        builder.Services.AddScoped(_ => database.NewContextFor(Caller.Value!));
        if (pause is not null)
        {
            builder.Services.AddScoped<LibraryScopeResolver>();
            builder.Services.AddScoped<ILibraryScopeResolver>(s =>
                new PausingScopeResolver(s.GetRequiredService<LibraryScopeResolver>(), pause));
        }

        var app = builder.Build();
        app.MapSongsEndpoints();
        return app;
    }

    private static async Task<(JsonElement Body, string? Etag)> GetAsync(
        WebApplication app, CurrentUser user, string route, string query)
    {
        Caller.Value = user;
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route
                && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(HttpMethods.Get));

        await using var scope = app.Services.CreateAsyncScope();
        using var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = route;
        http.Request.QueryString = new QueryString(query);
        http.Response.Body = body;
        await endpoint.RequestDelegate!(http);

        Assert.Equal(200, http.Response.StatusCode);
        var etag = http.Response.Headers.ETag.ToString();
        return (JsonDocument.Parse(Encoding.UTF8.GetString(body.ToArray())).RootElement, etag.Length > 0 ? etag : null);
    }

    /// <summary>The list read from the database alone, with nothing remembered from before.</summary>
    private static async Task<JsonElement> WholeListAsync(WebApplication app, CurrentUser user)
    {
        Caller.Value = user;
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = body;
        var list = await SongsEndpoints.ListSongs(
            services.GetRequiredService<MusicHoarderDbContext>(),
            services.GetRequiredService<ILibraryScopeResolver>(),
            services.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>(),
            services.GetRequiredService<IOptions<SyncOptions>>(),
            default);
        await list.ExecuteAsync(http);
        return JsonDocument.Parse(body.ToArray()).RootElement;
    }

    /// <summary>Sixty songs of the owner's with a video, a playlist link and a listener's state, and a grant for the friend.</summary>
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
        var songs = Enumerable.Range(0, 60).Select(i => new SongMetadata
        {
            OwnerUserId = Owner.Id,
            SourcePath = $"/source/{i}.flac",
            FileName = $"{i}.flac",
            Extension = ".flac",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = $"Artist {i % 5}",
            AlbumArtist = $"Artist {i % 5}",
            Album = $"Album {i % 3}",
            Title = $"Title {i}",
            LibraryBuildStatus = LibraryBuildStatus.Done,
            DestinationPath = $"/dest/{i}.flac",
        }).ToArray();
        db.Songs.AddRange(songs);
        db.LibraryShareGrants.Add(new LibraryShareGrant
        {
            OwnerUserId = Owner.Id,
            GranteeUserId = Friend.Id,
            Scope = ShareGrantScope.Library,
            CreatedAtUtc = DateTime.UtcNow,
        });
        var source = new WishlistSource { OwnerUserId = Owner.Id, Name = "Playlist" };
        db.WishlistSources.Add(source);
        await db.SaveChangesAsync();
        db.SongMusicVideos.Add(new SongMusicVideo { SongId = songs[0].Id, Status = MusicVideoStatus.Ready, FilePath = "/v/1.mp4" });
        db.UserSongStates.Add(new UserSongState { UserId = Friend.Id, SongId = songs[0].Id, PlayCount = 1 });
        db.WishlistItems.Add(new WishlistItem { OwnerUserId = Owner.Id, SpotifyTrackId = "track", Title = "Title 0", Artist = "Artist 0", DownloadedSongId = songs[0].Id });
        await db.SaveChangesAsync();
    }
}
