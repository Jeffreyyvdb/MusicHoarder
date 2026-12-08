using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// <c>GET /api/inbox/name-counts</c> and <c>GET /api/inbox/decision-counts</c> as the web shell
/// meets them: two numbers each under the names it reads, for the account that asked, with the
/// expected role gates.
/// </summary>
public class InboxCountsEndpointsTests
{
    [Fact]
    public async Task An_admin_gets_both_counts_for_their_own_account()
    {
        var detector = new FakeDetector(clusters: 6, albumPairs: 825);
        await using var app = NameCountsApp(TestCurrentUserAccessor.OwnerUser, detector);

        var (status, body) = await app.Send(HttpMethods.Get, "/api/inbox/name-counts");

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("""{"artists":6,"albums":825}""", body);
        Assert.Equal([TestUsers.OwnerId], detector.AskedFor);
    }

    [Fact]
    public async Task A_member_the_demo_account_and_a_stranger_get_nothing_counted()
    {
        var detector = new FakeDetector(clusters: 6, albumPairs: 825);

        foreach (var (caller, expected) in new[]
        {
            (TestCurrentUserAccessor.FriendUser, StatusCodes.Status403Forbidden),
            (TestCurrentUserAccessor.DemoUser, StatusCodes.Status403Forbidden),
            ((CurrentUser?)null, StatusCodes.Status401Unauthorized),
        })
        {
            await using var app = NameCountsApp(caller, detector);
            Assert.Equal(expected, (await app.Send(HttpMethods.Get, "/api/inbox/name-counts")).Status);
        }
        Assert.Empty(detector.AskedFor);
    }

    [Fact]
    public async Task Later_requests_count_the_stored_suggestions_without_detecting_again()
    {
        var detector = new FakeDetector(clusters: 6, albumPairs: 825);
        await using var app = NameCountsApp(TestCurrentUserAccessor.OwnerUser, detector);

        await app.Send(HttpMethods.Get, "/api/inbox/name-counts");
        detector.Clusters = 7;
        var (_, body) = await app.Send(HttpMethods.Get, "/api/inbox/name-counts");

        Assert.Equal("""{"artists":6,"albums":825}""", body);
        Assert.Single(detector.AskedFor);
    }

    [Fact]
    public async Task A_decision_that_succeeds_takes_its_suggestion_off_the_count_at_once()
    {
        var detector = new FakeDetector(clusters: 6, albumPairs: 825);
        await using var app = NameCountsApp(TestCurrentUserAccessor.OwnerUser, detector);
        await app.Send(HttpMethods.Get, "/api/inbox/name-counts");

        await app.Send(HttpMethods.Post, "/decide-and-fail");
        Assert.Equal("""{"artists":6,"albums":825}""", (await app.Send(HttpMethods.Get, "/api/inbox/name-counts")).Body);

        await app.Send(HttpMethods.Post, "/decide");
        Assert.Equal("""{"artists":5,"albums":825}""", (await app.Send(HttpMethods.Get, "/api/inbox/name-counts")).Body);
        Assert.Single(detector.AskedFor);
    }

    // A revert names no rows to remove; the page reads its report straight back, so the route
    // must not answer before the suggestions it restores are stored again.
    [Fact]
    public async Task A_decision_that_names_no_rows_detects_again_before_it_answers()
    {
        var detector = new FakeDetector(clusters: 6, albumPairs: 825);
        await using var app = NameCountsApp(TestCurrentUserAccessor.OwnerUser, detector);
        await app.Send(HttpMethods.Get, "/api/inbox/name-counts");

        detector.Clusters = 7;
        await app.Send(HttpMethods.Post, "/revert");

        Assert.Equal("""{"artists":7,"albums":825}""", (await app.Send(HttpMethods.Get, "/api/inbox/name-counts")).Body);
    }

    private static List<Endpoint> MappedBy(params Action<IEndpointRouteBuilder>[] maps)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        var routes = new AnyServiceRouteBuilder(app.Services);
        foreach (var map in maps)
            map(routes);
        return routes.DataSources.SelectMany(source => source.Endpoints).ToList();
    }

    private static bool Settles(Endpoint e) =>
        e.Metadata.GetMetadata<InboxCountsEndpoints.SettlesInboxNameSuggestionsMetadata>() is not null;

    // The three dedup route files hold nothing but name-page routes, so every write in them is a
    // decision and the list of routes is read from the route table: a new decision route that forgets
    // the marker fails here instead of leaving the Inbox counts stale.
    [Fact]
    public void Every_write_on_the_name_page_route_files_settles_the_stored_suggestions()
    {
        var unmarked = MappedBy(r => r.MapArtistDedupEndpoints(), r => r.MapAlbumDedupEndpoints(), r => r.MapDedupActionsEndpoints())
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>() is { } m && m.HttpMethods.Any(v => v is not "GET"))
            .Where(e => !Settles(e))
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? e.DisplayName)
            .ToList();

        Assert.True(
            unmarked.Count == 0,
            $"Decision routes that do not call .SettlesInboxNameSuggestions(...): {string.Join(", ", unmarked)}. "
            + "The Inbox name counts are stored suggestion rows, so a decision that does not remove or re-detect its rows "
            + "leaves a count that disagrees with the page; give the route an InboxNameDecision naming what it settled.");
    }

    // EnrichmentEndpoints mixes pipeline routes with the one heal that is a name-page decision, so
    // that single route is named.
    [Fact]
    public void The_split_album_heal_settles_the_stored_suggestions()
    {
        var marked = MappedBy(r => r.MapEnrichmentEndpoints())
            .Where(Settles)
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName);

        Assert.Equal(["HealSplitAlbums"], marked);
    }

    [Fact]
    public async Task DecisionCounts_counts_active_live_duplicate_clusters_and_latest_ai_flagged_grades()
    {
        var dbName = Guid.NewGuid().ToString("N");
        await using var db = NewDb(dbName);

        var s1 = AddSong(db, 1);
        var s2 = AddSong(db, 2);
        var s3 = AddSong(db, 3);
        var s4 = AddSong(db, 4);
        var s5 = AddSong(db, 5);
        var deleted = AddSong(db, 6, deleted: true);
        var s7 = AddSong(db, 7);

        // Cluster 1: {s1, s2, s3} via two active links
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = TestUsers.OwnerId, SongIdLow = s1.Id, SongIdHigh = s2.Id,
            Status = DuplicateLinkStatus.Active, Reasons = DuplicateMatchReason.Metadata, DetectedAtUtc = DateTime.UtcNow,
        });
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = TestUsers.OwnerId, SongIdLow = s2.Id, SongIdHigh = s3.Id,
            Status = DuplicateLinkStatus.Active, Reasons = DuplicateMatchReason.Metadata, DetectedAtUtc = DateTime.UtcNow,
        });
        // Dismissed link: must not count
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = TestUsers.OwnerId, SongIdLow = s4.Id, SongIdHigh = s5.Id,
            Status = DuplicateLinkStatus.Dismissed, Reasons = DuplicateMatchReason.Metadata, DetectedAtUtc = DateTime.UtcNow,
        });
        // Active link to a soft-deleted song: leaves only 1 live member, must not form a cluster
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = TestUsers.OwnerId, SongIdLow = s4.Id, SongIdHigh = deleted.Id,
            Status = DuplicateLinkStatus.Active, Reasons = DuplicateMatchReason.Metadata, DetectedAtUtc = DateTime.UtcNow,
        });

        // AI grades: s1 Wrong (counts), s2 Questionable (counts), s3 superseded Wrong -> Good (does not count),
        // deleted Wrong (does not count), s7 Good (does not count).
        db.SongQualityGrades.AddRange(
            Grade(s1.Id, SongQualityVerdict.Wrong, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Grade(s2.Id, SongQualityVerdict.Questionable, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Grade(s3.Id, SongQualityVerdict.Wrong, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Grade(s3.Id, SongQualityVerdict.Good, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)),
            Grade(deleted.Id, SongQualityVerdict.Wrong, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Grade(s7.Id, SongQualityVerdict.Good, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync();

        var (status, body) = await GetDecisionCounts(TestCurrentUserAccessor.OwnerUser, dbName);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("""{"dupes":1,"ai":2}""", body);
    }

    [Fact]
    public async Task DecisionCounts_excludes_dismissed_ai_flagged_grades()
    {
        var dbName = Guid.NewGuid().ToString("N");
        await using var db = NewDb(dbName);

        var s1 = AddSong(db, 1);
        var s2 = AddSong(db, 2);
        var dismissed = Grade(s1.Id, SongQualityVerdict.Wrong, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        dismissed.DismissedAtUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        db.SongQualityGrades.AddRange(
            dismissed,
            Grade(s2.Id, SongQualityVerdict.Questionable, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync();

        var (status, body) = await GetDecisionCounts(TestCurrentUserAccessor.OwnerUser, dbName);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("""{"dupes":0,"ai":1}""", body);
    }

    [Fact]
    public async Task DecisionCounts_allows_demo_and_rejects_member_and_anonymous()
    {
        var dbName = Guid.NewGuid().ToString("N");
        Assert.Equal(StatusCodes.Status200OK, (await GetDecisionCounts(TestCurrentUserAccessor.DemoUser, dbName)).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, (await GetDecisionCounts(TestCurrentUserAccessor.FriendUser, dbName)).Status);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await GetDecisionCounts(null, dbName)).Status);
    }

    private static MusicHoarderDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(name).Options);

    private static SongMetadata AddSong(MusicHoarderDbContext db, int n, bool deleted = false)
    {
        var song = new SongMetadata
        {
            OwnerUserId = TestUsers.OwnerId,
            SourcePath = $"/music/song{n}.mp3",
            FileName = $"song{n}.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null,
        };
        db.Songs.Add(song);
        db.SaveChanges();
        return song;
    }

    private static SongQualityGrade Grade(int songId, SongQualityVerdict verdict, DateTime at) => new()
    {
        SongId = songId,
        OwnerUserId = TestUsers.OwnerId,
        Verdict = verdict,
        Score = verdict == SongQualityVerdict.Good ? 85 : 30,
        GradedAtUtc = at,
    };

    // Through the mapped route rather than the handler, so the admin gate is part of what is tested.
    private static TestApp NameCountsApp(CurrentUser? caller, IInboxNameDetector detector)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(detector);
        builder.Services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(caller));
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new MusicEnricherOptions { SourceDirectory = "/source", DestinationDirectory = "/dest" }));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<BackgroundWorkStatus>();
        builder.Services.AddSingleton<InboxNameSuggestionRefresher>();
        var app = builder.Build();
        app.MapInboxCountsEndpoints();
        app.MapPost("/decide", () => Results.Ok())
            .SettlesInboxNameSuggestions(_ => new InboxNameDecision.ArtistNames(["Artist 0"]));
        app.MapPost("/revert", () => Results.Ok()).SettlesInboxNameSuggestions(_ => null);
        app.MapPost("/decide-and-fail", () => Results.BadRequest())
            .SettlesInboxNameSuggestions(_ => new InboxNameDecision.ArtistNames(["Artist 1"]));
        return new TestApp(app);
    }

    private sealed class TestApp(WebApplication app) : IAsyncDisposable
    {
        public async Task<(int Status, string Body)> Send(string method, string path)
        {
            var endpoint = Assert.Single(
                ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
                e => e.RoutePattern.RawText == path);
            Assert.Equal([method], endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);

            using var scope = app.Services.CreateScope();
            var body = new MemoryStream();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Method = method;
            http.Response.Body = body;
            http.SetEndpoint(endpoint);
            await endpoint.RequestDelegate!(http);
            return (http.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private static async Task<(int Status, string Body)> GetDecisionCounts(CurrentUser? caller, string dbName)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IInboxNameDetector>(new FakeDetector(0, 0));
        builder.Services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(caller));
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName));
        var app = builder.Build();
        app.MapInboxCountsEndpoints();
        var endpoint = Assert.Single(
            ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText == "/api/inbox/decision-counts");
        Assert.Equal(["GET"], endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);

        using var scope = app.Services.CreateScope();
        var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Method = HttpMethods.Get;
        http.Response.Body = body;
        http.SetEndpoint(endpoint);
        await endpoint.RequestDelegate!(http);
        return (http.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>Builds a route table without the handlers' services: every class or interface parameter counts as one.</summary>
    private sealed class AnyServiceRouteBuilder(IServiceProvider inner) : IEndpointRouteBuilder, IServiceProvider, IServiceProviderIsService
    {
        public IServiceProvider ServiceProvider => this;
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => throw new NotSupportedException();

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProviderIsService) ? this : inner.GetService(serviceType);

        public bool IsService(Type serviceType) =>
            (serviceType.IsInterface || serviceType.IsClass) && serviceType != typeof(string) && !serviceType.IsArray;
    }

    /// <summary>Reports <see cref="Clusters"/> one-spelling clusters named "Artist 0", "Artist 1", … and as many album pairs.</summary>
    private sealed class FakeDetector(int clusters, int albumPairs) : IInboxNameDetector
    {
        public List<Guid> AskedFor { get; } = [];
        public int Clusters { get; set; } = clusters;

        public Task<InboxNameReports> DetectAsync(Guid ownerUserId, bool splitAlbums, CancellationToken ct = default)
        {
            AskedFor.Add(ownerUserId);
            var report = new ArtistDuplicateReport(
                [.. Enumerable.Range(0, Clusters).Select(i => new ArtistDuplicateCluster($"Artist {i}", [new ArtistNameStat($"Artist {i}", 1, [])], []))],
                []);
            var pairs = Enumerable.Range(0, albumPairs)
                .Select(i => new AlbumDuplicatePair("a", "A", $"Album {i}", 1, $"Album {i} (x)", 1, null, "near"))
                .ToList();
            return Task.FromResult(new InboxNameReports(report, pairs, []));
        }

        public Task<byte[]?> StampAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public Task<string?> ActivityAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
    }
}
