using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Invariants;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// The demo account shows what an invited member who may request music gets, so it may read its own
/// wishlist and no admin route; a member gets no admin route either. Runs each route's real request
/// delegate, so the filters are the ones the route table actually wires.
///
/// <para>
/// Services are dummies: a caller the filter rejects never reaches the handler, and a caller it
/// admits reaches a handler that cannot run. Binding does not depend on the caller, so a route that
/// answers a member 403 cleanly has bound its arguments, and anything other than that 403 for the
/// demo on the same route means the filter let it through.
/// </para>
/// </summary>
public class DemoReadAccessTests
{
    /// <summary>The reads the demo account may make past a gate it does not hold.</summary>
    private static readonly string[] DemoRoutes =
    [
        "/api/wishlist",
        "/api/wishlist/sources",
    ];

    public static TheoryData<string> DemoReadableRoutes => new(DemoRoutes);

    /// <summary>Admin reads: the demo's screens call none of them.</summary>
    public static TheoryData<string> AdminOnlyReads => new()
    {
        "/api/history",
        "/api/library/artists/duplicates",
        "/api/library/dedup/actions",
        "/api/shares",
        "/api/shares/stats",
        "/api/shares/{id:int}/stats",
        "/api/albums/detail",
        "/api/albums/timeline",
        "/api/albums/quality/overview",
        "/api/library/albums/duplicates",
        "/api/inbox/decision-counts",
        "/api/library/duplicates",
        "/api/quality/overview",
        "/api/quality/directories",
        "/api/quality/songs",
        "/api/quality/songs/{id:int}",
        "/api/quality/export/songs/{id:int}",
        "/api/quality/export/directory",
        "/api/quality/export/library",
        "/library/directory-tree",
        "/library/directory-tree/files",
        "/api/quality/trial/status",
        "/api/quality/trial/labels/queue",
        "/api/quality/trial/report",
        "/api/snapshots",
        "/api/playlist-sync",
        "/api/enrichment/split-albums",
        "/api/albums/quality/progress",
        "/api/quality/progress",
        "/api/clean-edits",
        "/api/clean-edits/progress",
        "/api/inbox/name-counts",
        "/api/background-work",
        "/api/background-work/{id}",
        "/api/settings/instance",
        "/api/song-reports",
    };

    [Theory]
    [MemberData(nameof(DemoReadableRoutes))]
    public async Task Demo_may_read_its_own_rows(string route)
    {
        var (status, error) = await Invoke(TestCurrentUserAccessor.DemoUser, "GET", route);
        Assert.False(status == StatusCodes.Status403Forbidden, $"demo got 403 ({error}) on {route}");
    }

    [Theory]
    [MemberData(nameof(DemoReadableRoutes))]
    [MemberData(nameof(AdminOnlyReads))]
    public async Task Member_is_still_refused(string route)
    {
        var (status, error) = await Invoke(TestCurrentUserAccessor.FriendUser, "GET", route);
        Assert.Equal(StatusCodes.Status403Forbidden, status);
        // The wishlist is a member's too, once the admin lets them download.
        Assert.Equal(route.StartsWith("/api/wishlist", StringComparison.Ordinal) ? "capability_required" : "admin_required", error);
    }

    [Theory]
    [MemberData(nameof(AdminOnlyReads))]
    public async Task Demo_is_refused_instance_wide_reads(string route)
    {
        var (status, error) = await Invoke(TestCurrentUserAccessor.DemoUser, "GET", route);
        Assert.Equal(StatusCodes.Status403Forbidden, status);
        Assert.Equal("admin_required", error);
    }

    [Theory]
    [MemberData(nameof(DemoReadableRoutes))]
    public async Task Admin_still_reads(string route)
    {
        var (status, _) = await Invoke(TestCurrentUserAccessor.OwnerUser, "GET", route);
        Assert.NotEqual(StatusCodes.Status403Forbidden, status);
    }

    [Fact]
    public void Only_the_vetted_reads_carry_the_demo_marker()
    {
        var marked = RouteTable.Routes
            .Where(r => r.Endpoint.Metadata.GetMetadata<DemoReadable>() is not null)
            .Select(r => $"{string.Join(",", r.Methods)} {r.Pattern}")
            .Order()
            .ToList();

        Assert.Equal(
            DemoRoutes.Select(r => $"GET {RouteTable.Normalize(r)}").Order().ToList(),
            marked);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task The_marker_never_admits_a_write(string method)
    {
        var endpoint = RouteTable.Resolve("GET", "/api/wishlist")!.Endpoint;
        var (status, error) = await RunFilter(TestCurrentUserAccessor.DemoUser, method, endpoint);
        Assert.Equal(StatusCodes.Status403Forbidden, status);
        Assert.Equal("admin_required", error);
    }

    // --- Helpers -----------------------------------------------------------------------------

    private static async Task<(int? Status, string? Error)> Invoke(CurrentUser caller, string method, string route)
    {
        var match = RouteTable.Routes.Single(r =>
            r.Methods.Contains(method) && r.Pattern == RouteTable.Normalize(route));
        var outcome = await RouteHarness.EndpointAsync(caller, method, match.SamplePath);
        if (outcome.Threw) return (null, null);
        return (outcome.Status, outcome.Error);
    }

    private static async Task<(int? Status, string? Error)> RunFilter(CurrentUser caller, string method, Endpoint endpoint)
    {
        var http = NewContext(caller, method, endpoint);
        var filter = new RequireCapabilityFilter(Capability.Administer, "admin_required");
        var result = await filter.InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http), _ => ValueTask.FromResult<object?>("next"));
        if (result is "next") return (null, null);
        var status = result?.GetType().GetProperty("StatusCode")?.GetValue(result) as int?;
        var value = result?.GetType().GetProperty("Value")?.GetValue(result);
        return (status, value?.GetType().GetProperty("error")?.GetValue(value) as string);
    }

    private static DefaultHttpContext NewContext(CurrentUser caller, string method, Endpoint endpoint)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(caller));
        services.AddLogging();
        var http = new DefaultHttpContext { RequestServices = new InertServices(services.BuildServiceProvider()) };
        http.Request.Method = method;
        http.Response.Body = new MemoryStream();
        http.SetEndpoint(endpoint);
        return http;
    }
}
