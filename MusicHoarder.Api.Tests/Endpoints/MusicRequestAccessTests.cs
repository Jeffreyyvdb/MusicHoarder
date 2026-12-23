using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Invariants;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// Who may use the routes through which music is asked for. Every route under the request surfaces
/// is named here with the access it is meant to have, and each is run for an admin, the demo, and a
/// member with and without <see cref="Capability.DownloadMusic"/>: once against
/// <see cref="MemberWriteGuardMiddleware"/> alone, once against the route's own filters alone, and
/// once through both, as production runs them.
/// </summary>
public class MusicRequestAccessTests
{
    public enum Access
    {
        /// <summary>A read for an account that may download.</summary>
        RequestRead,

        /// <summary>The same, which the demo account may also read.</summary>
        RequestReadWithDemo,

        /// <summary>A write for an account that may download, where the instance can store it.</summary>
        RequestWrite,

        AdminRead,
        AdminWrite,

        /// <summary>A read every signed-in account has.</summary>
        AnyAccount,
    }

    private static readonly (string Route, Access Access)[] Table =
    [
        ("GET /api/wishlist", Access.RequestReadWithDemo),
        ("GET /api/wishlist/sources", Access.RequestReadWithDemo),
        ("POST /api/wishlist/sources", Access.RequestWrite),
        ("PATCH /api/wishlist/sources/{id:int}", Access.RequestWrite),
        ("DELETE /api/wishlist/sources/{id:int}", Access.RequestWrite),
        ("GET /api/wishlist/items/{id:int}/candidates", Access.RequestRead),
        ("POST /api/wishlist/items/{id:int}/retry", Access.RequestWrite),
        ("POST /api/wishlist/items/retry-failed", Access.RequestWrite),
        ("DELETE /api/wishlist/items/{id:int}", Access.RequestWrite),
        ("POST /api/wishlist/complete-albums", Access.AdminWrite),
        ("POST /api/wishlist/download", Access.AdminWrite),

        ("POST /api/import/resolve", Access.RequestWrite),
        ("POST /api/import", Access.RequestWrite),

        ("GET /api/discover/playlists", Access.AnyAccount),
        ("GET /api/discover/playlists/{id}", Access.AnyAccount),
        ("POST /api/discover/resolve", Access.RequestWrite),

        ("GET /api/catalog/search", Access.RequestRead),
        ("GET /api/catalog/albums/{deezerId}", Access.AdminRead),
        ("GET /api/catalog/artists/{deezerId}", Access.AdminRead),
        ("GET /api/catalog/preview/{deezerId}", Access.RequestRead),
        ("GET /api/catalog/full/{deezerId}/resolve", Access.AdminRead),
        ("GET /api/catalog/full/{deezerId}", Access.AdminRead),

        ("GET /api/artists/discography", Access.RequestRead),
        ("POST /api/artists/catalog-link", Access.AdminWrite),
        ("POST /api/artists/acquire", Access.RequestWrite),
        ("GET /api/artists/search", Access.RequestRead),
        ("GET /api/artists/following", Access.RequestRead),
        ("POST /api/artists/following", Access.RequestWrite),
        ("PATCH /api/artists/following/{id:int}", Access.RequestWrite),
        ("DELETE /api/artists/following/{id:int}", Access.RequestWrite),
        ("POST /api/artists/following/{id:int}/check", Access.RequestWrite),
        ("GET /api/artists/suggestions", Access.RequestRead),
        ("GET /api/artists/image", Access.AnyAccount),
        ("GET /api/artists/images", Access.AnyAccount),

        ("POST /api/albums/tracks/{canonicalTrackId:int}/acquire", Access.AdminWrite),
    ];

    private static readonly string[] RequestSurfaces =
        ["/api/wishlist", "/api/import", "/api/discover", "/api/catalog", "/api/artists"];

    private static readonly Dictionary<string, CurrentUser> Callers = new()
    {
        ["admin"] = TestCurrentUserAccessor.OwnerUser,
        ["demo"] = TestCurrentUserAccessor.DemoUser,
        ["listener"] = Member(Capability.TrackListening),
        ["downloader"] = Member(Capability.DownloadMusic | Capability.TrackListening),
    };

    private const string Handler = "handler";

    public static TheoryData<string, Access, string> Cases()
    {
        var data = new TheoryData<string, Access, string>();
        foreach (var (route, access) in Table)
            foreach (var caller in Callers.Keys)
                data.Add(route, access, caller);
        return data;
    }

    public static TheoryData<string> RequestWrites() =>
        new(Table.Where(r => r.Access == Access.RequestWrite).Select(r => r.Route));

    [Fact]
    public void Every_route_of_the_request_surfaces_is_in_the_table()
    {
        var mapped = RouteTable.Routes
            .Where(r => RequestSurfaces.Any(surface => r.Pattern == surface || r.Pattern.StartsWith(surface + "/", StringComparison.Ordinal)))
            .SelectMany(r => r.Methods.Select(verb => $"{verb} {r.Pattern}"))
            .Order()
            .ToList();
        var listed = Table.Select(r => r.Route).Where(r => RequestSurfaces.Any(s => r.Contains(s, StringComparison.Ordinal))).Order().ToList();

        Assert.Equal(mapped, listed);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_member_write_guard_alone_answers_as_the_table_says(string route, Access access, string caller)
    {
        var (method, path) = Sample(route);

        var outcome = await RouteHarness.GuardAsync(Callers[caller], method, path);

        // The guard is the member's alone, and has no say over a read.
        var expected = (access, caller) switch
        {
            (Access.RequestWrite, "listener") => "403 capability_required",
            (Access.AdminWrite, "listener" or "downloader") => "403 member_write_denied",
            (_, "demo") when !RouteTable.IsSafe(method) => "403 demo_read_only",
            _ => "200",
        };
        Assert.Equal(expected, outcome.ToString());
        if (expected == "403 capability_required")
            Assert.Equal(nameof(Capability.DownloadMusic), outcome.Text("capability"));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_routes_own_gate_alone_answers_as_the_table_says(string route, Access access, string caller)
    {
        var (method, path) = Sample(route);

        var outcome = await RouteHarness.EndpointAsync(Callers[caller], method, path, Hosted);

        var expected = (access, caller) switch
        {
            (Access.AnyAccount, _) or (_, "admin") or (Access.RequestReadWithDemo, "demo") => Handler,
            (Access.RequestRead or Access.RequestReadWithDemo or Access.RequestWrite, "downloader") => Handler,
            (Access.RequestRead or Access.RequestReadWithDemo or Access.RequestWrite, "listener") => "403 capability_required",
            _ => "403 admin_required",
        };
        Assert.Equal(expected, Reached(outcome));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Through_both_a_request_reaches_its_handler_only_for_the_callers_the_table_admits(
        string route, Access access, string caller)
    {
        var (method, path) = Sample(route);

        var outcome = await RouteHarness.SendAsync(Callers[caller], method, path, Hosted);

        var admitted = (access, caller) switch
        {
            (Access.AnyAccount, _) or (_, "admin") => true,
            (Access.RequestReadWithDemo, "demo") => true,
            (Access.RequestRead or Access.RequestReadWithDemo or Access.RequestWrite, "downloader") => true,
            _ => false,
        };
        Assert.Equal(admitted ? Handler : "refused", outcome.Admitted ? Handler : "refused");
    }

    [Fact]
    public async Task A_storage_filter_exception_is_not_counted_as_handler_entry()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RouteHarness.EndpointAsync(
            Callers["downloader"], "POST", "/api/import",
            services => services.Configure<MusicEnricherOptions>(_ =>
                throw new InvalidOperationException("Storage filter failed."))));

        Assert.Equal("Storage filter failed.", error.Message);
    }

    [Theory]
    [MemberData(nameof(RequestWrites))]
    public async Task Without_hosted_storage_a_request_write_is_refused_to_everyone_but_the_library_owner(string route)
    {
        var (method, path) = Sample(route);
        var secondAdmin = new CurrentUser(TestUsers.SecondFriendId, "admin2@test.local", UserRole.Admin, "Second admin");

        foreach (var caller in new[] { Callers["downloader"], secondAdmin })
        {
            var refused = await RouteHarness.SendAsync(caller, method, path, Folders);

            Assert.Equal(StatusCodes.Status409Conflict, refused.Status);
            Assert.Equal(MemberRequests.NeedsHostedStorage, refused.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(refused.Text("detail")));
        }

        Assert.Equal(Handler, Reached(await RouteHarness.SendAsync(Callers["admin"], method, path, Folders)));
    }

    [Theory]
    [InlineData("GET /api/wishlist")]
    [InlineData("GET /api/artists/following")]
    [InlineData("GET /api/catalog/search")]
    public async Task Without_hosted_storage_a_member_still_reads_what_they_already_have(string route)
    {
        var (method, path) = Sample(route);

        Assert.Equal(Handler, Reached(await RouteHarness.SendAsync(Callers["downloader"], method, path, Folders)));
    }

    [Theory]
    [InlineData("POST", "/api/wishlist")]
    [InlineData("DELETE", "/api/wishlist/sources")]
    [InlineData("POST", "/api/wishlist/sources/7/sync")]
    [InlineData("POST", "/api/wishlist/items/abc/retry")]
    [InlineData("PUT", "/api/wishlist/items/7")]
    [InlineData("POST", "/api/import/resolve/extra")]
    [InlineData("POST", "/api/artists")]
    [InlineData("POST", "/api/artists/following/7/check/again")]
    [InlineData("DELETE", "/api/artists/following")]
    [InlineData("POST", "/api/catalog/search")]
    [InlineData("POST", "/api/spotify/connect")]
    [InlineData("PUT", "/api/settings")]
    public async Task A_path_that_only_resembles_a_request_route_stays_closed_to_a_downloader(string method, string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Response.Body = new MemoryStream();
        var passed = false;

        await new MemberWriteGuardMiddleware(_ => { passed = true; return Task.CompletedTask; })
            .InvokeAsync(http, new TestCurrentUserAccessor(Callers["downloader"]));

        Assert.False(passed);
        Assert.Equal(StatusCodes.Status403Forbidden, http.Response.StatusCode);
    }

    private static CurrentUser Member(Capability capabilities) =>
        new(TestUsers.FriendId, "member@test.local", UserRole.Member, "Member", capabilities);

    private static (string Method, string Path) Sample(string route)
    {
        var parts = route.Split(' ');
        var found = RouteTable.Routes.Single(r => r.Pattern == parts[1] && r.Methods.Contains(parts[0]));
        return (parts[0], found.SamplePath);
    }

    /// <summary>A handler that ran, however it then fared on inert services, is one the gates let through.</summary>
    private static string Reached(RouteOutcome outcome) => outcome.Admitted ? Handler : outcome.ToString();

    private static void Hosted(IServiceCollection services) =>
        services.Configure<MusicEnricherOptions>(o => o.StorageMode = StorageMode.Hosted);

    private static void Folders(IServiceCollection services) =>
        services.Configure<MusicEnricherOptions>(o => o.StorageMode = StorageMode.Folders);
}
