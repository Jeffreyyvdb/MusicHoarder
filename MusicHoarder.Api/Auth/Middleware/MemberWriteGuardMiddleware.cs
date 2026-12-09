using System.Text.RegularExpressions;

namespace MusicHoarder.Api.Auth.Middleware;

/// <summary>
/// Deny-by-default write guard for member accounts: a member may issue safe (GET/HEAD/OPTIONS)
/// requests freely, but every unsafe verb is rejected unless it matches an explicit allowance.
///
/// <para>
/// Deny-by-default is the whole point, for the same reason as
/// <see cref="DemoReadOnlyMiddleware"/>: guarding each mutation endpoint individually means the
/// next one somebody adds is member-writable because they forgot. Admin-only surfaces are
/// additionally gated by <c>RequireAdmin()</c>, but that is defence in depth, not the primary
/// control. <b>Extend the allowlist; never weaken the default.</b>
/// </para>
///
/// <para>
/// Matching is by route pattern, not prefix. A prefix rule is dangerous here: allowing
/// <c>/songs/</c> so a member can like a track would also allow <c>DELETE /songs/7</c>, which
/// soft-deletes the admin's row. Each entry therefore pins the verb and the exact shape, and may
/// additionally require a <see cref="Capability"/> the admin has granted.
/// </para>
///
/// <para>
/// Admins, demo, and anonymous requests pass through untouched — they are handled by the sibling
/// middlewares. Runs after <see cref="AuthenticationMiddleware"/> so the
/// <see cref="CurrentUser"/> is resolved.
/// </para>
/// </summary>
public sealed partial class MemberWriteGuardMiddleware
{
    /// <param name="Method">The exact verb. A rule never spans verbs.</param>
    /// <param name="Pattern">Anchored, case-insensitive path pattern.</param>
    /// <param name="Required">
    /// The capability the admin must have granted, or <see cref="Capability.None"/> for allowances
    /// that are inherent to holding an account at all (ending your own session, pairing your own
    /// phone, enrolling your own passkey).
    /// </param>
    private sealed record WriteRule(string Method, Regex Pattern, Capability Required);

    // Session and account self-management. None of these touch anyone else's data: they end the
    // caller's own session, enrol a passkey on the caller's own account, accept an invite addressed to the caller, or switch between accounts
    // the browser already holds.
    private static readonly WriteRule[] Rules =
    [
        Exact("POST", "/api/auth/logout"),
        Prefix("POST", "/api/auth/webauthn/authenticate"),
        Prefix("POST", "/api/auth/webauthn/register"),
        Prefix("POST", "/api/auth/webauthn/credentials"),
        Prefix("DELETE", "/api/auth/webauthn/credentials"),
        Exact("POST", "/api/invite/accept"),
        // Switch to another account already parked in this browser. Possession of the alts cookie
        // is the credential — see AccountSwitchService.
        Prefix("POST", "/api/auth/switch"),
        // Sign in with an emailed link while still holding a session: "Add an account" (the
        // callback forwards the browser's cookies so the current account gets parked). The emailed
        // token is the credential; these grant nothing an anonymous caller lacks.
        Exact("POST", "/api/auth/request-link"),
        Exact("POST", "/api/auth/consume"),

        // Playback sync between the caller's own devices: report this device's player, and
        // remote-control or hand over to another of the caller's devices. Keyed by the caller's
        // user id throughout, so it can never reach another account's session. Exact on purpose:
        // the rest of /api/playback is reads.
        Exact("POST", "/api/playback/state"),
        Exact("POST", "/api/playback/command"),

        // Chat and its notifications. Every chat route acts on the caller's own conversations —
        // ChatService checks membership on each — and a push subscription is saved for the caller
        // only. Exact shapes, so a future chat route is not member-writable by accident.
        Exact("POST", "/api/chat/conversations"),
        Exact("POST", "/api/chat/send"),
        new("POST", ChatConversationRoute(@"messages"), Capability.None),
        new("POST", ChatConversationRoute(@"read"), Capability.None),
        Exact("POST", "/api/push/subscriptions"),
        Exact("POST", "/api/push/unsubscribe"),
        Exact("POST", "/api/push/devices"),
        Exact("POST", "/api/push/devices/remove"),
        Exact("POST", "/api/push/test"),

        // NOTE: PATCH /api/auth/me (rename yourself) is deliberately NOT here, matching the
        // behaviour before this middleware was renamed. A member cannot set their own display
        // name. That is arguably wrong, but widening it is a product decision, not a refactor.

        // Listening state. These write a UserSongState row keyed to the caller, never the
        // grantor's song row — see SongsEndpoints.LikeSong. Note how narrow the patterns are:
        // "/songs/{id}/like" is allowed while "/songs/{id}" (soft-delete) is not.
        Song("POST", "like", Capability.TrackListening),
        Song("DELETE", "like", Capability.TrackListening),
        Song("POST", "played", Capability.TrackListening),
        new("POST", new Regex(@"^/api/listening/skips/?$", RegexOptions.IgnoreCase), Capability.TrackListening),

        // The caller's own playlists. Playlist rows are filtered to their owner, so an id that is not
        // the caller's is a 404, and every song added is checked against what the caller may read —
        // see PlaylistsEndpoints. One rule per verb and shape: nothing else under /api/playlists.
        Exact("POST", "/api/playlists"),
        Playlist("PATCH", ""),
        Playlist("DELETE", ""),
        Playlist("POST", "/songs"),
        Playlist("PUT", "/songs"),
        Playlist("DELETE", @"/songs/\d+"),

        // Asking for music, for an account the admin has let download. Every one of these reads or
        // writes the caller's own wishlist, sources and follows through the per-user query filter, and
        // what it queues is fetched into the caller's own library. One rule per verb and shape, ids as
        // digits: the operator's neighbours (/api/wishlist/download, /complete-albums,
        // /api/artists/catalog-link, /api/albums/tracks/{id}/acquire) match none of them.
        Request("POST", "/api/wishlist/sources"),
        Request("PATCH", @"/api/wishlist/sources/\d+"),
        Request("DELETE", @"/api/wishlist/sources/\d+"),
        Request("POST", @"/api/wishlist/items/\d+/retry"),
        Request("POST", "/api/wishlist/items/retry-failed"),
        Request("DELETE", @"/api/wishlist/items/\d+"),
        Request("POST", "/api/import/resolve"),
        Request("POST", "/api/import"),
        Request("POST", "/api/discover/resolve"),
        Request("POST", "/api/artists/acquire"),
        Request("POST", "/api/artists/following"),
        Request("PATCH", @"/api/artists/following/\d+"),
        Request("DELETE", @"/api/artists/following/\d+"),
        Request("POST", @"/api/artists/following/\d+/check"),

        // A public share link's open/play beacons. Anyone on the internet holding the link may send
        // these, so a member who happens to be signed in when they open one must too — otherwise
        // their visit silently goes uncounted. They write a ShareVisit row and nothing else.
        new("POST", ShareBeacon(@"visit"), Capability.None),
        new("POST", ShareBeacon(@"songs/\d+/play"), Capability.None),
    ];

    private readonly RequestDelegate _next;

    public MemberWriteGuardMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, ICurrentUserAccessor currentUser)
    {
        if (currentUser.User is not { } user || !user.IsMember)
        {
            await _next(context);
            return;
        }

        if (IsSafeMethod(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var rule = Match(context.Request.Method, context.Request.Path.Value);
        if (rule is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "member_write_denied" });
            return;
        }

        if (rule.Required != Capability.None && !user.Can(rule.Required))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "capability_required",
                capability = rule.Required.ToString(),
            });
            return;
        }

        await _next(context);
    }

    private static WriteRule? Match(string method, string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        foreach (var rule in Rules)
        {
            if (HttpMethods.Equals(rule.Method, method) && rule.Pattern.IsMatch(path))
                return rule;
        }
        return null;
    }

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static WriteRule Exact(string method, string path) =>
        new(method, new Regex($"^{Regex.Escape(path)}/?$", RegexOptions.IgnoreCase), Capability.None);

    /// <summary>A route plus anything below it. Use only where every child is equally safe.</summary>
    private static WriteRule Prefix(string method, string path) =>
        new(method, new Regex($"^{Regex.Escape(path)}(/.*)?$", RegexOptions.IgnoreCase), Capability.None);

    private static WriteRule Song(string method, string action, Capability required) =>
        new(method, new Regex($@"^/songs/\d+/{Regex.Escape(action)}/?$", RegexOptions.IgnoreCase), required);

    /// <summary><c>/api/playlists/{id}</c> plus an exact tail (a regex fragment, e.g. <c>/songs/\d+</c>).</summary>
    private static WriteRule Playlist(string method, string tailPattern) =>
        new(method, new Regex($@"^/api/playlists/\d+{tailPattern}/?$", RegexOptions.IgnoreCase), Capability.None);

    /// <summary>
    /// One exact request route (a regex with literal slashes and <c>\d+</c> ids), for a holder of
    /// <see cref="Capability.DownloadMusic"/>.
    /// </summary>
    private static WriteRule Request(string method, string pathPattern) =>
        new(method, new Regex($"^{pathPattern}/?$", RegexOptions.IgnoreCase), Capability.DownloadMusic);

    /// <summary><c>/api/share/{token}/{leaf}</c>, with the token one path segment.</summary>
    private static Regex ShareBeacon(string leafPattern) =>
        new($@"^/api/share/[^/]+/{leafPattern}/?$", RegexOptions.IgnoreCase);

    /// <summary><c>/api/chat/conversations/{guid}/{leaf}</c>.</summary>
    private static Regex ChatConversationRoute(string leafPattern) =>
        new($@"^/api/chat/conversations/[0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}/{leafPattern}/?$", RegexOptions.IgnoreCase);
}
