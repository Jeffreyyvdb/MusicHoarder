namespace MusicHoarder.Api.Auth.Middleware;

/// <summary>
/// Rejects unauthenticated requests to any non-allowlisted path. Runs after
/// <see cref="AuthenticationMiddleware"/>.
/// </summary>
public sealed class RequireAuthMiddleware
{
    // Whole surfaces that work without a session.
    private static readonly string[] AllowlistedPrefixes =
    [
        "/api/auth/",
        "/api/cast/", // signed short-lived Google Cast stream & cover URLs — token-scoped (15m, single song + user)
        "/api/share/", // anonymous shared-song links — token-scoped, does NOT cover the owner-only /api/shares
        "/api/invite/", // anonymous friend-invite peek/accept — token-scoped, does NOT cover the owner-only /api/people/invites
        "/rest/", // OpenSubsonic / Subsonic 1.16.1 REST facade — SubsonicAuthEndpointFilter enforces app-token auth and returns HTTP 200 error code 40
        "/openapi/",
        "/scalar/",
    ];

    // Single routes. Each is that path and nothing below or beside it, so a route added later is
    // never anonymous because its path starts like one of these.
    private static readonly string[] AllowlistedPaths =
    [
        "/api/version",
        "/api/version/latest", // the update-check endpoint
        // Machine-to-machine instance sync: no cookie session exists on these requests. The
        // allowlist entry is NOT the gate — SyncApiKeyFilter on the endpoints enforces the shared
        // X-Sync-Key (and 404s unless this instance is a configured receiver). /api/sync/status is
        // deliberately absent: it's a normal cookie-authed endpoint.
        "/api/sync/check",
        "/api/sync/upload",
        "/api/sync/like",
        "/health",
        "/alive",
        "/scalar",
    ];

    private readonly RequestDelegate _next;

    public RequireAuthMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, ICurrentUserAccessor currentUser)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        if (IsAllowlisted(path))
        {
            await _next(context);
            return;
        }

        if (currentUser.User is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "unauthenticated" });
            return;
        }

        await _next(context);
    }

    private static bool IsAllowlisted(string path)
    {
        foreach (var prefix in AllowlistedPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var exact = path.Length > 1 && path.EndsWith('/') ? path.AsSpan(0, path.Length - 1) : path.AsSpan();
        foreach (var allowed in AllowlistedPaths)
        {
            if (exact.Equals(allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
