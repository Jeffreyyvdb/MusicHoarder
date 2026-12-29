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
/// <c>/songs/</c> so a member can like a track would also allow <c>PATCH /songs/7/metadata</c>, which
/// is the admin's. Each entry therefore pins the verb and the exact shape, and may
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
        new("POST", AuthLogoutPattern(), Capability.None),
        // Ask for the caller's own account to be deleted, and take that back.
        new("POST", AuthDeletionRequestPattern(), Capability.None),
        new("DELETE", AuthDeletionRequestPattern(), Capability.None),
        new("POST", WebAuthnAuthenticatePattern(), Capability.None),
        new("POST", WebAuthnRegisterPattern(), Capability.None),
        new("DELETE", WebAuthnCredentialsPattern(), Capability.None),
        new("POST", InviteAcceptPattern(), Capability.None),
        // Switch to another account already parked in this browser. Possession of the alts cookie
        // is the credential — see AccountSwitchService.
        new("POST", AuthSwitchPattern(), Capability.None),
        // Sign in with an emailed link while still holding a session: "Add an account" (the
        // callback forwards the browser's cookies so the current account gets parked). The emailed
        // token is the credential; these grant nothing an anonymous caller lacks.
        new("POST", AuthRequestLinkPattern(), Capability.None),
        new("POST", AuthConsumePattern(), Capability.None),
        new("POST", AuthLoginPasswordPattern(), Capability.None),
        new("PUT", AuthPasswordPattern(), Capability.None),
        new("DELETE", AuthPasswordPattern(), Capability.None),
        new("POST", AuthSubsonicTokenPattern(), Capability.None),
        new("DELETE", AuthSubsonicTokenPattern(), Capability.None),
        new("POST", AuthPairingCreatePattern(), Capability.None),
        new("POST", AuthPairingExchangePattern(), Capability.None),
        new("POST", AuthQuickConnectInitiatePattern(), Capability.None),
        new("POST", AuthQuickConnectPollPattern(), Capability.None),
        new("POST", AuthQuickConnectApprovePattern(), Capability.None),

        // Playback sync between the caller's own devices: report this device's player, and
        // remote-control or hand over to another of the caller's devices. Keyed by the caller's
        // user id throughout, so it can never reach another account's session. Exact on purpose:
        // the rest of /api/playback is reads.
        new("POST", PlaybackStatePattern(), Capability.None),
        new("POST", PlaybackCommandPattern(), Capability.None),

        // Chat and its notifications. Every chat route acts on the caller's own conversations —
        // ChatService checks membership on each — and a push subscription is saved for the caller
        // only. Exact shapes, so a future chat route is not member-writable by accident.
        new("POST", ChatConversationsPattern(), Capability.None),
        new("POST", ChatSendPattern(), Capability.None),
        new("POST", ChatConversationMessagesPattern(), Capability.None),
        new("POST", ChatConversationReadPattern(), Capability.None),
        new("POST", PushSubscriptionsPattern(), Capability.None),
        new("POST", PushUnsubscribePattern(), Capability.None),
        new("POST", PushDevicesPattern(), Capability.None),
        new("POST", PushDevicesRemovePattern(), Capability.None),
        new("POST", PushTestPattern(), Capability.None),

        // NOTE: PATCH /api/auth/me (rename yourself) is deliberately NOT here, matching the
        // behaviour before this middleware was renamed. A member cannot set their own display
        // name. That is arguably wrong, but widening it is a product decision, not a refactor.

        // Listening state. These write a UserSongState row keyed to the caller, never the
        // grantor's song row — see SongsEndpoints.LikeSong. Note how narrow the patterns are:
        // "/songs/{id}/like" is allowed while "/songs/{id}/lyrics/preferred" is not.
        new("POST", SongLikePattern(), Capability.TrackListening),
        new("DELETE", SongLikePattern(), Capability.TrackListening),
        new("PUT", SongRatingPattern(), Capability.TrackListening),
        new("POST", SongPlayedPattern(), Capability.TrackListening),
        new("POST", ListeningSkipsPattern(), Capability.TrackListening),

        // The caller's own songs: remove one, report a wrong download, and decide an uncertain match
        // (with its Undo). db.Songs is filtered to the caller, so another account's song is a 404, and
        // none of these touch a stored file: SongReportService deletes files for the library owner only.
        // Getting another copy asks for DownloadMusic in the route itself, since a plain report does not.
        new("DELETE", SongByIdPattern(), Capability.None),
        new("POST", SongReportPattern(), Capability.None),
        new("PATCH", SongManualReviewPattern(), Capability.None),
        new("POST", SongsBulkApprovePattern(), Capability.None),
        new("POST", SongResetEnrichmentPattern(), Capability.None),

        // Per-user scrobbling: each member manages only their own credentials/preferences (scoped
        // by ambient OwnerUserId filter) and dispatches scrobbles/Now Playing for their own plays.
        new("PATCH", ScrobblingPreferencesPattern(), Capability.None),
        new("POST", ScrobblingLastFmTestPattern(), Capability.None),
        new("DELETE", ScrobblingLastFmPattern(), Capability.None),
        new("PUT", ScrobblingListenBrainzPattern(), Capability.None),
        new("POST", ScrobblingListenBrainzTestPattern(), Capability.None),
        new("DELETE", ScrobblingListenBrainzPattern(), Capability.None),
        new("POST", ScrobblingNowPlayingPattern(), Capability.TrackListening),
        new("POST", ScrobblingScrobblePattern(), Capability.TrackListening),
        new("POST", ScrobblingQueueRetryPattern(), Capability.None),
        new("DELETE", ScrobblingQueueFailedPattern(), Capability.None),

        // The caller's own playlists. Playlist rows are filtered to their owner, so an id that is not
        // the caller's is a 404, and every song added is checked against what the caller may read —
        // see PlaylistsEndpoints. One rule per verb and shape: nothing else under /api/playlists.
        new("POST", PlaylistsPattern(), Capability.None),
        new("POST", PlaylistSmartPattern(), Capability.None),
        new("POST", PlaylistSmartPreviewPattern(), Capability.None),
        new("POST", PlaylistImportPreviewPattern(), Capability.None),
        new("POST", PlaylistImportPattern(), Capability.None),
        new("PATCH", PlaylistByIdPattern(), Capability.None),
        new("DELETE", PlaylistByIdPattern(), Capability.None),
        new("PUT", PlaylistCoverPattern(), Capability.None),
        new("DELETE", PlaylistCoverPattern(), Capability.None),
        new("PUT", PlaylistRulesPattern(), Capability.None),
        new("POST", PlaylistSongsPattern(), Capability.None),
        new("PUT", PlaylistSongsPattern(), Capability.None),
        new("POST", PlaylistSongsRemovePattern(), Capability.None),
        new("DELETE", PlaylistSongByIdPattern(), Capability.None),
        new("POST", PlaylistCollaboratorsPattern(), Capability.None),
        new("PATCH", PlaylistCollaboratorByIdPattern(), Capability.None),
        new("DELETE", PlaylistCollaboratorByIdPattern(), Capability.None),
        new("DELETE", PlaylistCollaboratorsMePattern(), Capability.None),

        // Asking for music, for an account the admin has let download. Every one of these reads or
        // writes the caller's own wishlist, sources and follows through the per-user query filter, and
        // what it queues is fetched into the caller's own library. One rule per verb and shape, ids as
        // digits: the operator's neighbours (/api/wishlist/download, /complete-albums,
        // /api/artists/catalog-link, /api/albums/tracks/{id}/acquire) match none of them.
        new("POST", WishlistSourcesPattern(), Capability.DownloadMusic),
        new("PATCH", WishlistSourceByIdPattern(), Capability.DownloadMusic),
        new("DELETE", WishlistSourceByIdPattern(), Capability.DownloadMusic),
        new("POST", WishlistItemRetryPattern(), Capability.DownloadMusic),
        new("POST", WishlistItemsRetryFailedPattern(), Capability.DownloadMusic),
        new("DELETE", WishlistItemByIdPattern(), Capability.DownloadMusic),
        new("POST", ImportResolvePattern(), Capability.DownloadMusic),
        new("POST", ImportPattern(), Capability.DownloadMusic),
        new("DELETE", ImportLikePattern(), Capability.DownloadMusic),
        new("POST", DiscoverResolvePattern(), Capability.DownloadMusic),
        new("POST", ArtistsAcquirePattern(), Capability.DownloadMusic),
        new("POST", ArtistsFollowingPattern(), Capability.DownloadMusic),
        new("PATCH", ArtistsFollowingByIdPattern(), Capability.DownloadMusic),
        new("DELETE", ArtistsFollowingByIdPattern(), Capability.DownloadMusic),
        new("POST", ArtistsFollowingCheckPattern(), Capability.DownloadMusic),

        // A public share link's open/play beacons. Anyone on the internet holding the link may send
        // these, so a member who happens to be signed in when they open one must too — otherwise
        // their visit silently goes uncounted. They write a ShareVisit row and nothing else.
        new("POST", ShareBeaconVisitPattern(), Capability.None),
        new("POST", ShareBeaconSongPlayPattern(), Capability.None),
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

        if (DemoReadOnlyMiddleware.IsSafeMethod(context.Request.Method))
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

    [GeneratedRegex(@"^/api/auth/logout/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthLogoutPattern();

    [GeneratedRegex(@"^/api/auth/deletion-request/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthDeletionRequestPattern();

    [GeneratedRegex(@"^/api/auth/webauthn/authenticate(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebAuthnAuthenticatePattern();

    [GeneratedRegex(@"^/api/auth/webauthn/register(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebAuthnRegisterPattern();

    [GeneratedRegex(@"^/api/auth/webauthn/credentials(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebAuthnCredentialsPattern();

    [GeneratedRegex(@"^/api/invite/accept/?$", RegexOptions.IgnoreCase)]
    private static partial Regex InviteAcceptPattern();

    [GeneratedRegex(@"^/api/auth/switch(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthSwitchPattern();

    [GeneratedRegex(@"^/api/auth/request-link/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthRequestLinkPattern();

    [GeneratedRegex(@"^/api/auth/consume/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthConsumePattern();

    [GeneratedRegex(@"^/api/auth/login-password/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthLoginPasswordPattern();

    [GeneratedRegex(@"^/api/auth/password/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthPasswordPattern();

    [GeneratedRegex(@"^/api/auth/subsonic-token/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthSubsonicTokenPattern();

    [GeneratedRegex(@"^/api/auth/pairing/create/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthPairingCreatePattern();

    [GeneratedRegex(@"^/api/auth/pairing/exchange/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthPairingExchangePattern();

    [GeneratedRegex(@"^/api/auth/quick-connect/initiate/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthQuickConnectInitiatePattern();

    [GeneratedRegex(@"^/api/auth/quick-connect/poll/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthQuickConnectPollPattern();

    [GeneratedRegex(@"^/api/auth/quick-connect/approve/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthQuickConnectApprovePattern();

    [GeneratedRegex(@"^/api/playback/state/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackStatePattern();

    [GeneratedRegex(@"^/api/playback/command/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackCommandPattern();

    [GeneratedRegex(@"^/api/chat/conversations/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChatConversationsPattern();

    [GeneratedRegex(@"^/api/chat/send/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChatSendPattern();

    [GeneratedRegex(@"^/api/chat/conversations/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/messages/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChatConversationMessagesPattern();

    [GeneratedRegex(@"^/api/chat/conversations/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/read/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChatConversationReadPattern();

    [GeneratedRegex(@"^/api/push/subscriptions/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PushSubscriptionsPattern();

    [GeneratedRegex(@"^/api/push/unsubscribe/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PushUnsubscribePattern();

    [GeneratedRegex(@"^/api/push/devices/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PushDevicesPattern();

    [GeneratedRegex(@"^/api/push/devices/remove/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PushDevicesRemovePattern();

    [GeneratedRegex(@"^/api/push/test/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PushTestPattern();

    [GeneratedRegex(@"^/songs/\d+/like/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongLikePattern();

    [GeneratedRegex(@"^/api/songs/\d+/rating/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongRatingPattern();

    [GeneratedRegex(@"^/songs/\d+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongByIdPattern();

    [GeneratedRegex(@"^/api/songs/\d+/report/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongReportPattern();

    [GeneratedRegex(@"^/songs/\d+/manual-review/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongManualReviewPattern();

    [GeneratedRegex(@"^/songs/bulk-approve/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongsBulkApprovePattern();

    [GeneratedRegex(@"^/songs/\d+/reset-enrichment/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongResetEnrichmentPattern();

    [GeneratedRegex(@"^/songs/\d+/played/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SongPlayedPattern();

    [GeneratedRegex(@"^/api/listening/skips/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ListeningSkipsPattern();

    [GeneratedRegex(@"^/api/scrobbling/preferences/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingPreferencesPattern();

    [GeneratedRegex(@"^/api/scrobbling/lastfm/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingLastFmPattern();

    [GeneratedRegex(@"^/api/scrobbling/lastfm/test/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingLastFmTestPattern();

    [GeneratedRegex(@"^/api/scrobbling/listenbrainz/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingListenBrainzPattern();

    [GeneratedRegex(@"^/api/scrobbling/listenbrainz/test/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingListenBrainzTestPattern();

    [GeneratedRegex(@"^/api/scrobbling/now-playing/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingNowPlayingPattern();

    [GeneratedRegex(@"^/api/scrobbling/scrobble/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingScrobblePattern();

    [GeneratedRegex(@"^/api/scrobbling/queue/retry/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingQueueRetryPattern();

    [GeneratedRegex(@"^/api/scrobbling/queue/failed/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrobblingQueueFailedPattern();

    [GeneratedRegex(@"^/api/playlists/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistsPattern();

    [GeneratedRegex(@"^/api/playlists/smart/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistSmartPattern();

    [GeneratedRegex(@"^/api/playlists/smart/preview/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistSmartPreviewPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/rules/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistRulesPattern();

    [GeneratedRegex(@"^/api/playlists/import/preview/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistImportPreviewPattern();

    [GeneratedRegex(@"^/api/playlists/import/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistImportPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistByIdPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/cover/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistCoverPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/songs/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistSongsPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/songs/remove/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistSongsRemovePattern();

    [GeneratedRegex(@"^/api/playlists/\d+/songs/\d+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistSongByIdPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/collaborators/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistCollaboratorsPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/collaborators/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistCollaboratorByIdPattern();

    [GeneratedRegex(@"^/api/playlists/\d+/collaborators/me/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistCollaboratorsMePattern();

    [GeneratedRegex(@"^/api/wishlist/sources/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WishlistSourcesPattern();

    [GeneratedRegex(@"^/api/wishlist/sources/\d+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WishlistSourceByIdPattern();

    [GeneratedRegex(@"^/api/wishlist/items/\d+/retry/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WishlistItemRetryPattern();

    [GeneratedRegex(@"^/api/wishlist/items/retry-failed/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WishlistItemsRetryFailedPattern();

    [GeneratedRegex(@"^/api/wishlist/items/\d+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WishlistItemByIdPattern();

    [GeneratedRegex(@"^/api/import/resolve/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ImportResolvePattern();

    [GeneratedRegex(@"^/api/import/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ImportPattern();

    [GeneratedRegex(@"^/api/import/[0-9]+/like/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ImportLikePattern();

    [GeneratedRegex(@"^/api/discover/resolve/?$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscoverResolvePattern();

    [GeneratedRegex(@"^/api/artists/acquire/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistsAcquirePattern();

    [GeneratedRegex(@"^/api/artists/following/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistsFollowingPattern();

    [GeneratedRegex(@"^/api/artists/following/\d+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistsFollowingByIdPattern();

    [GeneratedRegex(@"^/api/artists/following/\d+/check/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistsFollowingCheckPattern();

    [GeneratedRegex(@"^/api/share/[^/]+/visit/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShareBeaconVisitPattern();

    [GeneratedRegex(@"^/api/share/[^/]+/songs/\d+/play/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ShareBeaconSongPlayPattern();
}
