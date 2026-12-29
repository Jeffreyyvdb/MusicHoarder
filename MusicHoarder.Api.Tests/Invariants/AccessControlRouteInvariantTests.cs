using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// The three request guards (<see cref="RequireAuthMiddleware"/>, <see cref="DemoReadOnlyMiddleware"/>,
/// <see cref="MemberWriteGuardMiddleware"/>) decide on the request path alone; the router decides
/// which endpoint runs. These checks run both, the real middleware and the real ASP.NET Core router
/// over the API's real route table, so "the guard admits a path" and "that path runs endpoint E"
/// are both read off the shipped code.
/// </summary>
public class AccessControlRouteInvariantTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public enum Guard { Anonymous, Demo, Member }

    private static readonly CurrentUser MemberAll =
        new(TestUsers.FriendId, "m@test.local", UserRole.Member, "M", CapabilityDefaults.All);

    internal static bool Admits(Guard guard, string method, string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = new PathString(path);
        http.Response.Body = new MemoryStream();
        var passed = false;
        RequestDelegate next = _ =>
        {
            passed = true;
            return Task.CompletedTask;
        };
        var task = guard switch
        {
            Guard.Anonymous => new RequireAuthMiddleware(next).InvokeAsync(http, new TestCurrentUserAccessor(null)),
            Guard.Demo => new DemoReadOnlyMiddleware(next).InvokeAsync(http, new TestCurrentUserAccessor(TestCurrentUserAccessor.DemoUser)),
            _ => new MemberWriteGuardMiddleware(next).InvokeAsync(http, new TestCurrentUserAccessor(MemberAll)),
        };
        task.GetAwaiter().GetResult();
        return passed;
    }

    private static readonly Dictionary<Guard, string[]> Intended = new()
    {
        [Guard.Anonymous] =
        [
            "GET /api/auth/accounts", "POST /api/auth/consume", "POST /api/auth/demo-login",
            "GET /api/auth/deleted-accounts", "GET /api/auth/export",
            "GET /api/auth/deletion-request", "POST /api/auth/deletion-request", "DELETE /api/auth/deletion-request",
            "POST /api/auth/logout", "GET /api/auth/me", "PATCH /api/auth/me",
            "PUT /api/auth/password", "DELETE /api/auth/password",
            "POST /api/auth/pairing/create", "POST /api/auth/pairing/exchange",
            "POST /api/auth/quick-connect/initiate", "POST /api/auth/quick-connect/poll",
            "POST /api/auth/quick-connect/approve",
            "POST /api/auth/login-password", "POST /api/auth/request-link",
            "POST /api/auth/setup", "GET /api/auth/setup-status", "POST /api/auth/switch",
            "GET /api/auth/subsonic-token", "POST /api/auth/subsonic-token", "DELETE /api/auth/subsonic-token",
            "POST /api/auth/webauthn/authenticate/begin", "POST /api/auth/webauthn/authenticate/complete",
            "GET /api/auth/webauthn/credentials", "DELETE /api/auth/webauthn/credentials/{id:guid}",
            "GET /api/auth/webauthn/credentials/signal", "POST /api/auth/webauthn/register/begin",
            "POST /api/auth/webauthn/register/complete",
            "GET /api/cast/songs/{id:int}/cover", "GET /api/cast/songs/{id:int}/stream",
            "GET /api/invite/{token}", "POST /api/invite/accept",
            "GET /api/share/{token}", "GET /api/share/{token}/songs/{id:int}/cover",
            "GET /api/share/{token}/songs/{id:int}/lyrics", "POST /api/share/{token}/songs/{id:int}/play",
            "GET /api/share/{token}/songs/{id:int}/stream", "GET /api/share/{token}/songs/{id:int}/video/stream",
            "POST /api/share/{token}/visit",
            "POST /api/sync/check", "POST /api/sync/like", "POST /api/sync/upload",
            "GET /api/version", "GET /api/version/latest",
            "GET /rest/{method}", "POST /rest/{method}",
        ],
        [Guard.Demo] =
        [
            "POST /api/auth/consume", "POST /api/auth/demo-login", "POST /api/auth/logout",
            "POST /api/auth/pairing/exchange",
            "POST /api/auth/quick-connect/initiate", "POST /api/auth/quick-connect/poll",
            "POST /api/auth/login-password", "POST /api/auth/request-link",
            "POST /api/auth/setup", "POST /api/auth/switch",
            "POST /api/auth/webauthn/authenticate/begin", "POST /api/auth/webauthn/authenticate/complete",
            "POST /api/invite/accept",
            "POST /api/share/{token}/songs/{id:int}/play", "POST /api/share/{token}/visit",
        ],
        [Guard.Member] =
        [
            "POST /api/auth/consume", "POST /api/auth/login-password", "POST /api/auth/logout",
            "PUT /api/auth/password", "DELETE /api/auth/password",
            "POST /api/auth/pairing/create", "POST /api/auth/pairing/exchange",
            "POST /api/auth/quick-connect/initiate", "POST /api/auth/quick-connect/poll",
            "POST /api/auth/quick-connect/approve",
            "POST /api/auth/deletion-request", "DELETE /api/auth/deletion-request",
            "POST /api/auth/request-link", "POST /api/auth/switch",
            "POST /api/auth/subsonic-token", "DELETE /api/auth/subsonic-token",
            "POST /api/auth/webauthn/authenticate/begin", "POST /api/auth/webauthn/authenticate/complete",
            "DELETE /api/auth/webauthn/credentials/{id:guid}",
            "POST /api/auth/webauthn/register/begin", "POST /api/auth/webauthn/register/complete",
            "POST /api/invite/accept",
            "POST /api/listening/skips",
            "POST /api/artists/acquire", "POST /api/artists/following",
            "PATCH /api/artists/following/{id:int}", "DELETE /api/artists/following/{id:int}",
            "POST /api/artists/following/{id:int}/check",
            "POST /api/discover/resolve", "POST /api/import", "POST /api/import/resolve",
            "DELETE /api/import/{wishlistItemId:int}/like",
            "POST /api/wishlist/items/retry-failed", "POST /api/wishlist/items/{id:int}/retry",
            "DELETE /api/wishlist/items/{id:int}",
            "POST /api/wishlist/sources", "PATCH /api/wishlist/sources/{id:int}", "DELETE /api/wishlist/sources/{id:int}",
            "POST /api/chat/conversations", "POST /api/chat/conversations/{id:guid}/messages",
            "POST /api/chat/conversations/{id:guid}/read", "POST /api/chat/send",
            "POST /api/playback/command", "POST /api/playback/state",
            "POST /api/playlists", "POST /api/playlists/smart", "POST /api/playlists/smart/preview",
            "POST /api/playlists/import", "POST /api/playlists/import/preview",
            "PATCH /api/playlists/{id:int}", "DELETE /api/playlists/{id:int}",
            "PUT /api/playlists/{id:int}/cover", "DELETE /api/playlists/{id:int}/cover",
            "PUT /api/playlists/{id:int}/rules",
            "POST /api/playlists/{id:int}/songs", "PUT /api/playlists/{id:int}/songs",
            "POST /api/playlists/{id:int}/songs/remove",
            "DELETE /api/playlists/{id:int}/songs/{songId:int}",
            "POST /api/playlists/{id:int}/collaborators",
            "PATCH /api/playlists/{id:int}/collaborators/{userId:guid}",
            "DELETE /api/playlists/{id:int}/collaborators/{userId:guid}",
            "DELETE /api/playlists/{id:int}/collaborators/me",
            "POST /api/push/devices", "POST /api/push/devices/remove",
            "POST /api/push/subscriptions", "POST /api/push/test", "POST /api/push/unsubscribe",
            "DELETE /api/scrobbling/lastfm", "POST /api/scrobbling/lastfm/test",
            "PUT /api/scrobbling/listenbrainz", "DELETE /api/scrobbling/listenbrainz",
            "POST /api/scrobbling/listenbrainz/test",
            "POST /api/scrobbling/now-playing", "PATCH /api/scrobbling/preferences",
            "POST /api/scrobbling/queue/retry", "DELETE /api/scrobbling/queue/failed",
            "POST /api/scrobbling/scrobble",
            "POST /api/share/{token}/songs/{id:int}/play", "POST /api/share/{token}/visit",
            "PUT /api/songs/{id:int}/rating", "POST /api/songs/{id:int}/report", "DELETE /songs/{id:int}",
            "PATCH /songs/{id:int}/manual-review", "POST /songs/{id:int}/reset-enrichment", "POST /songs/bulk-approve",
            "POST /songs/{id:int}/like", "DELETE /songs/{id:int}/like", "POST /songs/{id:int}/played",
        ],
    };

    private static bool Applies(Guard guard, string verb) => guard == Guard.Anonymous || !RouteTable.IsSafe(verb);

    private static string Label(string verb, RouteTable.Route r) => $"{verb} {r.Pattern}";

    [Fact]
    public void The_route_table_is_the_one_the_app_maps_and_every_sample_path_routes_back_to_its_route()
    {
        Assert.True(RouteTable.MapCalls.Count >= 40, $"read {RouteTable.MapCalls.Count} Map calls from MapMusicHoarderEndpoints");
        Assert.All(RouteTable.MapCalls, m => Assert.StartsWith("Map", m.Name));
        Assert.True(RouteTable.Routes.Count > 200, $"{RouteTable.Routes.Count} routes");
        foreach (var r in RouteTable.Routes)
        {
            foreach (var verb in r.Methods)
                Assert.True(RouteTable.Resolve(verb, r.SamplePath) == r, $"{verb} {r.SamplePath} does not route to {r}");
        }
    }

    [Fact]
    public void No_endpoint_answers_both_a_safe_and_an_unsafe_verb_or_any_verb()
    {
        var mixed = RouteTable.Routes
            .Where(r => r.Methods.Contains("*")
                || r.Methods.Any(RouteTable.IsSafe) && r.Methods.Any(m => !RouteTable.IsSafe(m)))
            .Select(r => r.ToString())
            .ToList();
        Assert.True(mixed.Count == 0, "endpoints a safe verb reaches that also take writes: " + string.Join("; ", mixed));
    }

    [Theory]
    [InlineData(Guard.Anonymous)]
    [InlineData(Guard.Demo)]
    [InlineData(Guard.Member)]
    public void Each_guard_admits_exactly_its_intended_routes(Guard guard)
    {
        var admitted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var r in RouteTable.Routes)
        {
            foreach (var verb in r.Methods)
            {
                if (Applies(guard, verb) && Admits(guard, verb, r.SamplePath))
                    admitted.Add(Label(verb, r));
            }
        }

        var expected = new SortedSet<string>(Intended[guard], StringComparer.Ordinal);
        Assert.True(expected.SetEquals(admitted),
            $"{guard}: admitted but not intended [{string.Join("; ", admitted.Except(expected))}], "
            + $"intended but refused [{string.Join("; ", expected.Except(admitted))}]");
    }

    /// <summary>
    /// Spellings of a path that reach the router after Kestrel has decoded it (Kestrel keeps
    /// <c>%2F</c> encoded and removes dot segments, so neither <c>/../</c> nor a decoded slash is a
    /// separate case): letter case, trailing and doubled slashes, an encoded slash in place of each
    /// separator, every way to extend it, and non-ASCII, overflowing and zero-padded numbers in
    /// numeric segments, which <c>\d+</c> accepts and the router's <c>int</c> constraint may not.
    /// </summary>
    internal static IEnumerable<string> Variants(string path)
    {
        yield return path;
        yield return path.ToUpperInvariant();
        yield return string.Concat(path.Select((c, i) => i % 2 == 0 ? char.ToUpperInvariant(c) : c));
        yield return path + "/";
        yield return path + "//";
        yield return path + "x";
        yield return path + "/x";
        yield return path + "/x/y";
        yield return path + "%2F";
        yield return path + "%2Fx";
        yield return path + ".";
        yield return path + " ";
        yield return path + ";x";
        yield return "/" + path;
        var segments = path.Split('/');
        for (var i = 1; i < segments.Length; i++)
        {
            yield return string.Join("/", segments.Take(i)) + "//" + string.Join("/", segments.Skip(i));
            if (i > 1)
                yield return string.Join("/", segments.Take(i)) + "%2F" + string.Join("/", segments.Skip(i));
            if (segments[i].All(char.IsAsciiDigit) && segments[i].Length > 0)
            {
                foreach (var n in new[] { "٧", "١٢", "99999999999", "0007", "0", "-7", "+7", "7.0", "7%2F8" })
                    yield return string.Join("/", segments.Take(i).Append(n).Concat(segments.Skip(i + 1)));
            }
            if (segments[i].StartsWith("tok", StringComparison.Ordinal))
            {
                foreach (var t in new[] { "a%2Fb", "visit", "songs", "", "%2E%2E" })
                    yield return string.Join("/", segments.Take(i).Append(t).Concat(segments.Skip(i + 1)));
            }
        }
        if (segments.Length > 2)
            yield return string.Join("/", segments.Take(segments.Length - 1));
    }

    [Theory]
    [InlineData(Guard.Anonymous)]
    [InlineData(Guard.Demo)]
    [InlineData(Guard.Member)]
    public void No_spelling_of_any_routed_path_lets_a_guard_reach_an_endpoint_it_does_not_intend(Guard guard)
    {
        var intended = new HashSet<string>(Intended[guard], StringComparer.Ordinal);
        var paths = RouteTable.Routes.SelectMany(r => Variants(r.SamplePath)).Distinct(StringComparer.Ordinal).ToList();
        var leaks = new List<string>();
        var checkedCount = 0;
        foreach (var path in paths)
        {
            foreach (var verb in RouteTable.Verbs)
            {
                if (!Applies(guard, verb)) continue;
                checkedCount++;
                if (!Admits(guard, verb, path)) continue;
                var target = RouteTable.Resolve(verb, path);
                if (target is not null && !intended.Contains(Label(verb, target)))
                    leaks.Add($"{verb} {path} -> {target}");
            }
        }
        output.WriteLine($"{guard}: {paths.Count} distinct paths, {checkedCount} (verb, path) requests, {RouteTable.Routes.Count} routes");
        Assert.True(checkedCount > 10_000, $"only {checkedCount} requests checked");
        Assert.True(leaks.Count == 0, $"{guard} admits {leaks.Count} request(s) the router sends to an unintended endpoint: " + string.Join("; ", leaks.Take(20)));
    }

    [Fact]
    public async Task Anonymous_admitted_routes_outside_the_anonymous_surface_refuse_an_anonymous_caller()
    {
        string[] servesAnonymous =
        [
            "GET /api/auth/deleted-accounts", // names only the deleted ones among the ids asked about
            "POST /api/auth/consume", "POST /api/auth/demo-login", "POST /api/auth/logout",
            "POST /api/auth/pairing/exchange",
            "POST /api/auth/quick-connect/initiate", "POST /api/auth/quick-connect/poll",
            "POST /api/auth/login-password", "POST /api/auth/request-link",
            "POST /api/auth/setup", "GET /api/auth/setup-status",
            "POST /api/auth/webauthn/authenticate/begin", "POST /api/auth/webauthn/authenticate/complete",
            "GET /api/invite/{token}", "POST /api/invite/accept",
            "GET /api/share/{token}", "GET /api/share/{token}/songs/{id:int}/cover",
            "GET /api/share/{token}/songs/{id:int}/lyrics", "POST /api/share/{token}/songs/{id:int}/play",
            "GET /api/share/{token}/songs/{id:int}/stream", "GET /api/share/{token}/songs/{id:int}/video/stream",
            "POST /api/share/{token}/visit",
            "POST /api/sync/check", "POST /api/sync/like", "POST /api/sync/upload",
            "GET /api/version", "GET /api/version/latest",
            "GET /rest/{method}", "POST /rest/{method}",
        ];
        var serving = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var label in Intended[Guard.Anonymous])
        {
            var parts = label.Split(' ');
            var route = RouteTable.Routes.Single(r => r.Pattern == parts[1] && r.Methods.Contains(parts[0]));
            if (await ServesAnonymously(parts[0], route)) serving.Add(label);
        }
        var expected = new SortedSet<string>(servesAnonymous, StringComparer.Ordinal);
        Assert.True(expected.SetEquals(serving),
            $"serve anonymous callers unexpectedly: [{string.Join("; ", serving.Except(expected))}]; "
            + $"expected to serve but refuse: [{string.Join("; ", expected.Except(serving))}]");
    }

    private static async Task<bool> ServesAnonymously(string verb, RouteTable.Route route)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUserAccessor>(new TestCurrentUserAccessor(null));
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        var http = new DefaultHttpContext { RequestServices = new DummyServices(services.BuildServiceProvider()) };
        http.Request.Method = verb;
        http.Request.Path = route.SamplePath;
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream("{}"u8.ToArray());
        http.Response.Body = new MemoryStream();
        foreach (var p in route.Endpoint.RoutePattern.Parameters)
            http.Request.RouteValues[p.Name] = p.ParameterPolicies.Any(x => x.Content?.StartsWith("guid") == true)
                ? "0a1b2c3d-4e5f-4a6b-8c9d-e0f1a2b3c4d5" : "7";
        http.SetEndpoint(route.Endpoint);
        try
        {
            await route.Endpoint.RequestDelegate!(http);
        }
        catch (Exception)
        {
            return true;
        }
        return http.Response.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden);
    }

    private sealed class DummyServices(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            var real = inner.GetService(serviceType);
            if (real is not null) return real;
            if (serviceType.IsInterface)
                return DispatchProxy.Create(serviceType, typeof(ThrowingProxy));
            if (serviceType.IsClass && !serviceType.IsAbstract && serviceType != typeof(string))
                return RuntimeHelpers.GetUninitializedObject(serviceType);
            return null;
        }
    }

    public class ThrowingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("Dummy service used: the handler was reached.");
    }
}
