using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Composition;

/// <summary>
/// Answers the reads a page load starts with once per signed-in account, before the server listens.
/// The first call of each is many times slower than the next: it compiles the code, builds the EF
/// queries, opens database connections and fills the caches. Every deploy restarts the API, so
/// without this the first person to open the app after each one waited for all of that.
///
/// <para>
/// A deploy keeps the old API serving until the new one answers <c>/alive</c>, so nobody waits for
/// this instead. It only ever costs start-up time: a read that fails is logged and skipped, and all
/// of it stops at <see cref="Limit"/>, well inside the health check's start period.
/// </para>
/// </summary>
public static class StartupWarmUp
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>Each account holds a copy of its lists in memory, so only this many are prepared.</summary>
    internal const int MaxAccounts = 3;

    /// <summary>Endpoints as they are mapped, with the query the app sends.</summary>
    internal static readonly (string Route, string Query)[] Reads =
    [
        ("/songs", "?includeDeleted=false"),
        ("/api/albums", ""),
        ("/api/playlists/", ""),
        ("/overview", ""),
        ("/insights", ""),
        ("/api/history", ""),
        ("/api/listening/stats", ""),
        ("/api/chat/conversations", ""),
        ("/api/inbox/decision-counts", ""),
        ("/api/library/duplicates", ""),
        ("/api/quality/progress", ""),
        ("/api/quality/overview", ""),
        ("/api/enrichment/library-availability", ""),
        ("/api/background-work", ""),
    ];

    public static async Task WarmUpAsync(this WebApplication app)
    {
        var started = Stopwatch.GetTimestamp();
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            var accounts = await SignedInAccountsAsync(app.Services, limit.Token);
            foreach (var account in accounts)
            {
                await Task.WhenAll(EndpointsOf(app).Select(read => ReadAsync(app, account, read, limit.Token)))
                    .WaitAsync(limit.Token); // A read that does not watch its token is left behind.
            }
            app.Logger.LogInformation(
                "Warmed up for {Accounts} accounts in {ElapsedMs:F0} ms",
                accounts.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Warm-up stopped early; the first requests will be slower");
        }
    }

    /// <summary>The accounts that can load a page without signing in first, latest sign-in first.</summary>
    internal static async Task<List<CurrentUser>> SignedInAccountsAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var now = DateTime.UtcNow;
        return await db.Users
            .Where(u => !u.IsDisabled && u.Role != UserRole.Demo
                && db.Sessions.Any(s => s.UserId == u.Id && s.RevokedAtUtc == null && s.ExpiresAtUtc > now))
            .OrderByDescending(u => u.Role == UserRole.Admin)
            .ThenByDescending(u => u.LastLoginAtUtc)
            .Take(MaxAccounts)
            .Select(u => new CurrentUser(u.Id, u.Email, u.Role, u.DisplayName, u.Capabilities))
            .ToListAsync(ct);
    }

    internal static IEnumerable<(RouteEndpoint Endpoint, string Query)> EndpointsOf(IEndpointRouteBuilder app)
    {
        var gets = app.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(HttpMethods.Get) == true)
            .ToLookup(e => e.RoutePattern.RawText);
        return Reads.SelectMany(read => gets[read.Route].Select(endpoint => (endpoint, read.Query)));
    }

    private static async Task ReadAsync(
        WebApplication app, CurrentUser account, (RouteEndpoint Endpoint, string Query) read, CancellationToken ct)
    {
        var route = read.Endpoint.RoutePattern.RawText;
        try
        {
            await using var scope = app.Services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = ct };
            http.Request.Method = HttpMethods.Get;
            http.Request.Path = route;
            http.Request.QueryString = new QueryString(read.Query);
            http.Request.Headers.AcceptEncoding = "br";
            http.Response.Body = Stream.Null;
            http.SetEndpoint(read.Endpoint);
            http.Items[HttpContextCurrentUserAccessor.HttpContextItemKey] = account;
            scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = http;

            // Off this thread: a handler that compiles or computes before its first await would
            // otherwise make the others wait their turn.
            await Task.Run(() => read.Endpoint.RequestDelegate!(http), ct);
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Warm-up of {Route} failed", route);
        }
    }
}
