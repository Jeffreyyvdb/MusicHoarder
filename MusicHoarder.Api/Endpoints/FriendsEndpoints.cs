using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Owner-only management of friend accounts: minting/rotating/revoking email-bound invites,
/// listing friends, removing one (disable + kill sessions + revoke grants), and granting/revoking
/// what each friend can see. The friend-facing counterparts live in
/// <see cref="InviteEndpoints"/> (anonymous acceptance) and <see cref="SharedLibraryEndpoints"/>
/// (authenticated reads).
/// </summary>
public static class FriendsEndpoints
{
    public static IEndpointRouteBuilder MapFriendsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/people").WithTags("People").RequireAdmin();

        group.MapPatch("/{userId:guid}/capabilities", UpdateCapabilities)
            .WithName("UpdateMemberCapabilities")
            .WithSummary("Set what a member may do: download requests, listening state, re-sharing, admin.");

        group.MapPost("/invites", CreateInvite)
            .WithName("CreateFriendInvite")
            .WithSummary("Create (or rotate) the invite link for an email; the previous link stops working.");
        group.MapGet("/invites", ListInvites)
            .WithName("ListFriendInvites")
            .WithSummary("List pending (unconsumed, unexpired) invites.");
        group.MapDelete("/invites/{id:guid}", RevokeInvite)
            .WithName("RevokeFriendInvite")
            .WithSummary("Revoke a pending invite; the link stops working immediately.");

        group.MapGet("", ListFriends)
            .WithName("ListFriends")
            .WithSummary("List friend accounts with their active grants.");
        group.MapDelete("/{userId:guid}", RemoveFriend)
            .WithName("RemoveFriend")
            .WithSummary("Remove a friend: disables the account, kills its sessions, revokes its grants.");

        group.MapPost("/{userId:guid}/erase", EraseAccount)
            .WithName("EraseAccount")
            .WithSummary("Delete an account's data for good; the stored music files stay.");

        group.MapPost("/{userId:guid}/grants", CreateGrant)
            .WithName("CreateFriendGrant")
            .WithSummary("Grant a friend an album, an artist, or the whole library.");
        group.MapDelete("/{userId:guid}/grants/{grantId:int}", RevokeGrant)
            .WithName("RevokeFriendGrant")
            .WithSummary("Revoke a grant; the member's view updates on their next fetch.");

        return app;
    }

    public sealed record CreateInviteRequest(string Email, bool? SendEmail);
    public sealed record CreateGrantRequest(string Scope, string? Artist, string? Album);

    /// <param name="Capabilities">
    /// The complete desired set, by name — not a delta. Sending the whole set makes the request
    /// idempotent and means two admins toggling different switches cannot interleave into a state
    /// neither asked for.
    /// </param>
    public sealed record UpdateCapabilitiesRequest(string[] Capabilities);

    // ── Capabilities ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Set what one account may do. Withdrawing <see cref="Capability.Administer"/> demotes an
    /// administrator to <see cref="UserRole.Member"/>. Granting it promotes the account to
    /// <see cref="UserRole.Admin"/> in folder mode only (<see cref="CanMakeAdmins"/>).
    /// </summary>
    internal static async Task<IResult> UpdateCapabilities(
        Guid userId,
        UpdateCapabilitiesRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IAuthService authService,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        // Self-demotion is refused rather than handled: an admin who clears their own Administer
        // bit would immediately 403 out of this very endpoint, with no way back short of the
        // database. Refusing is kinder than a one-way door.
        if (userId == currentUser.UserId)
            return Results.BadRequest(new { error = "cannot_change_own_capabilities" });

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.Role == UserRole.Demo)
            return Results.NotFound(new { message = "Account not found." });

        if (!TryParseCapabilities(body.Capabilities, out var requested, out var unknown))
            return Results.BadRequest(new { error = "unknown_capability", capability = unknown });

        var shouldBeAdmin = (requested & Capability.Administer) == Capability.Administer;

        if (shouldBeAdmin && user.Role != UserRole.Admin && !CanMakeAdmins(options.Value))
            return Results.BadRequest(new { error = "cannot_grant_administer" });

        // A disabled account cannot sign in, so making it an admin would manufacture an admin that
        // can never act — and the last-admin guard below would then happily count it as cover for
        // demoting the only real one.
        if (shouldBeAdmin && user.IsDisabled)
            return Results.BadRequest(new { error = "cannot_promote_disabled_account" });

        // Demotion is the one path that can brick the instance, so it runs serializably.
        //
        // Under READ COMMITTED two admins demoting each other concurrently would each count the
        // other, both commit, and leave zero admins — recoverable only through the database.
        // Serializable makes one of them fail instead.
        //
        // It MUST go through CreateExecutionStrategy: this context is configured with Npgsql
        // connection resiliency, and a retrying strategy refuses a user-initiated transaction
        // outright (a 500, not a subtle bug). The strategy also re-runs the block on the
        // serialization failure that isolation level is there to produce, which is exactly the
        // behaviour we want. The change tracker is cleared per attempt so a retry re-reads rather
        // than re-applying a half-mutated entity.
        if (user.Role == UserRole.Admin && !shouldBeAdmin)
        {
            var strategy = db.Database.CreateExecutionStrategy();
            var lastAdmin = await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx =
                    await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

                var target = await db.Users.FirstAsync(u => u.Id == userId, ct);
                var otherAdmins = await db.Users.CountAsync(
                    u => u.Role == UserRole.Admin && !u.IsDisabled && u.Id != userId, ct);
                if (otherAdmins == 0) return true;

                target.Role = UserRole.Member;
                target.Capabilities = requested;

                // Old invites must stay revoked even if the account is promoted again.
                var nowUtc = DateTime.UtcNow;
                var invites = await db.Invites.IgnoreQueryFilters()
                    .Where(i => i.CreatedByUserId == userId
                        && i.ConsumedAtUtc == null
                        && i.RevokedAtUtc == null)
                    .ToListAsync(ct);
                foreach (var i in invites) i.RevokedAtUtc = nowUtc;

                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return false;
            });

            if (lastAdmin)
                return Results.BadRequest(new { error = "last_admin" });

            // The demoted account's cached session resolution still says Admin.
            authService.InvalidateUser(userId);

            // Re-read: the tracker was cleared inside the strategy, so `user` is detached.
            var saved = await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct);
            return CapabilitiesResponse(saved, options.Value);
        }

        user.Role = shouldBeAdmin ? UserRole.Admin : UserRole.Member;
        user.Capabilities = requested;
        await db.SaveChangesAsync(ct);

        // The role/capabilities a cached session resolution carries must not outlive this change.
        authService.InvalidateUser(userId);

        return CapabilitiesResponse(user, options.Value);
    }

    /// <summary>
    /// With hosted storage the accounts are guests on one person's server, so none becomes an administrator
    /// here. In folder mode a household can still share the administration.
    /// </summary>
    private static bool CanMakeAdmins(MusicEnricherOptions options) => options.StorageMode != StorageMode.Hosted;

    private static IResult CapabilitiesResponse(User user, MusicEnricherOptions options) => Results.Ok(new
    {
        user.Id,
        user.Email,
        user.DisplayName,
        Role = WireRole.ToWire(user.Role),
        IsAdmin = user.Role == UserRole.Admin,
        CanBeAdmin = user.Role == UserRole.Admin || CanMakeAdmins(options),
        Capabilities = WireRole.ToWire(CapabilityDefaults.Effective(user.Role, user.Capabilities)),
    });

    /// <summary>
    /// Parse capability names, rejecting anything unrecognized rather than ignoring it — a typo'd
    /// name must not silently read as "revoke that one".
    /// </summary>
    private static bool TryParseCapabilities(
        string[]? names, out Capability parsed, out string? unknown)
    {
        parsed = Capability.None;
        unknown = null;

        foreach (var name in names ?? [])
        {
            // Reject digits before parsing. Enum.TryParse happily reads "8" as Administer, so a
            // client could grant admin without ever naming it — and a typo'd number would land on
            // whatever flag happened to share that value. The wire contract is names only.
            if (string.IsNullOrWhiteSpace(name)
                || name.AsSpan().ContainsAnyInRange('0', '9')
                || !Enum.TryParse<Capability>(name, ignoreCase: true, out var value)
                || value == Capability.None
                || !Enum.IsDefined(value))
            {
                unknown = name;
                return false;
            }
            parsed |= value;
        }
        return true;
    }

    // ── Invites ─────────────────────────────────────────────────────────────────────────────

    internal static async Task<IResult> CreateInvite(
        CreateInviteRequest body,
        HttpContext ctx,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IAuthService authService,
        IMagicLinkSender sender,
        IOptions<FrontendOptions> frontendOptions,
        CancellationToken ct)
    {
        var email = body.Email?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            return Results.BadRequest(new { error = "email_required" });

        var frontendBase = FrontendUrlResolver.NormalizePublicBaseUrl(frontendOptions.Value.PublicBaseUrl);
        if (string.IsNullOrEmpty(frontendBase))
            return Results.Json(new { error = "frontend_base_url_not_configured" }, statusCode: 500);

        InviteMintResult? minted;
        try
        {
            minted = await authService.CreateOrRotateInviteAsync(currentUser.UserId, email, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent accept or revoke changed the invite row between our read and save.
            return Results.Conflict(new { error = "invite_state_changed" });
        }
        if (minted is null)
            return Results.BadRequest(new { error = "email_is_owner_or_demo" });

        // The raw token exists only in this response (the DB holds its hash), so the URL is
        // always returned — the caller is the authenticated owner, no enumeration concern.
        var inviteUrl = $"{frontendBase}/invite/{Uri.EscapeDataString(minted.RawToken)}";

        LinkDelivery? delivery = null;
        var emailSendFailed = false;
        if (body.SendEmail == true)
        {
            var inviter = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == currentUser.UserId, ct);
            try
            {
                delivery = await sender.SendInviteAsync(inviter!, minted.Invite.Email, inviteUrl, ct);
            }
            catch (Exception)
            {
                // The invite itself was minted; return its full metadata and one-time URL so the
                // admin can copy and share it manually even though email delivery failed.
                emailSendFailed = true;
            }
        }

        return Results.Ok(new
        {
            minted.Invite.Id,
            minted.Invite.Email,
            InviteUrl = inviteUrl,
            minted.Invite.ExpiresAtUtc,
            EmailSent = delivery == LinkDelivery.Email,
            EmailInLogs = delivery == LinkDelivery.Console,
            EmailSendFailed = emailSendFailed,
        });
    }

    internal static async Task<IResult> ListInvites(MusicHoarderDbContext db, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        // Query filter scopes to the calling owner's invites.
        var invites = await db.Invites.AsNoTracking()
            .Where(i => i.ConsumedAtUtc == null && i.RevokedAtUtc == null && i.ExpiresAtUtc > nowUtc)
            .OrderByDescending(i => i.CreatedAtUtc)
            .Select(i => new { i.Id, i.Email, i.CreatedAtUtc, i.ExpiresAtUtc })
            .ToListAsync(ct);
        return Results.Ok(invites);
    }

    internal static async Task<IResult> RevokeInvite(Guid id, MusicHoarderDbContext db, CancellationToken ct)
    {
        var invite = await db.Invites
            .FirstOrDefaultAsync(i => i.Id == id && i.ConsumedAtUtc == null && i.RevokedAtUtc == null, ct);
        if (invite is null)
            return Results.NotFound(new { message = $"Invite with id {id} not found." });

        invite.RevokedAtUtc = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent accept, revoke or rotate changed the invite between our read and save.
            return Results.Conflict(new { error = "invite_state_changed" });
        }
        return Results.NoContent();
    }

    // ── Friends + grants ────────────────────────────────────────────────────────────────────

    internal static async Task<IResult> ListFriends(
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var canMakeAdmins = CanMakeAdmins(options.Value);

        // Every real account except the caller's own and the shared demo login.
        //
        // Deliberately NOT filtered to Role == Member: promoting someone to admin would otherwise
        // drop them out of this list, leaving no way to demote them again short of the database.
        var friends = await db.Users.AsNoTracking()
            .Where(u => u.Role != UserRole.Demo && u.Id != currentUser.UserId && u.DeletedAtUtc == null)
            .OrderBy(u => u.CreatedAtUtc)
            .ToListAsync(ct);

        var friendIds = friends.Select(f => f.Id).ToList();
        var grants = await db.LibraryShareGrants.AsNoTracking()
            .Where(g => g.OwnerUserId == currentUser.UserId
                && g.RevokedAtUtc == null
                && friendIds.Contains(g.GranteeUserId))
            .OrderBy(g => g.CreatedAtUtc)
            .ToListAsync(ct);

        return Results.Ok(friends.Select(f => new
        {
            f.Id,
            f.Email,
            f.DisplayName,
            f.IsDisabled,
            f.CreatedAtUtc,
            f.LastLoginAtUtc,
            f.DeletionRequestedAtUtc,
            Role = WireRole.ToWire(f.Role),
            IsAdmin = f.Role == UserRole.Admin,
            CanBeAdmin = f.Role == UserRole.Admin || canMakeAdmins,
            // Effective, not stored: an admin holds everything regardless of their column, and the
            // toggles must show that rather than a misleading set of empty switches.
            Capabilities = WireRole.ToWire(CapabilityDefaults.Effective(f.Role, f.Capabilities)),
            Grants = grants
                .Where(g => g.GranteeUserId == f.Id)
                .Select(g => new
                {
                    g.Id,
                    Scope = g.Scope.ToString(),
                    Artist = g.ArtistDisplay,
                    Album = g.AlbumDisplay,
                    g.CreatedAtUtc,
                }),
        }));
    }

    internal static async Task<IResult> RemoveFriend(
        Guid userId,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IAuthService authService,
        CancellationToken ct)
    {
        // Role check first: this endpoint must never be able to touch the Owner or Demo rows.
        var friend = await db.Users
            .FirstOrDefaultAsync(u => u.Id == userId && u.Role == UserRole.Member, ct);
        if (friend is null)
            return Results.NotFound(new { message = $"Friend with id {userId} not found." });

        var nowUtc = DateTime.UtcNow;
        friend.IsDisabled = true;

        // Live sessions die on their next request: ResolveSessionAsync rejects disabled users,
        // but revoke the rows anyway so a later re-enable doesn't resurrect old cookies.
        var sessions = await db.Sessions
            .Where(s => s.UserId == userId && s.RevokedAtUtc == null)
            .ToListAsync(ct);
        foreach (var s in sessions) s.RevokedAtUtc = nowUtc;

        var grants = await db.LibraryShareGrants
            .Where(g => g.OwnerUserId == currentUser.UserId
                && g.GranteeUserId == userId
                && g.RevokedAtUtc == null)
            .ToListAsync(ct);
        foreach (var g in grants) g.RevokedAtUtc = nowUtc;

        // Removal ends every way back in: an unused invite for this email must not re-enable the
        // account later. Re-entry needs an invite minted after the removal.
        var invites = await db.Invites.IgnoreQueryFilters()
            .Where(i => (i.EmailNormalized == friend.EmailNormalized || i.CreatedByUserId == userId)
                && i.ConsumedAtUtc == null
                && i.RevokedAtUtc == null)
            .ToListAsync(ct);
        foreach (var i in invites) i.RevokedAtUtc = nowUtc;

        await db.SaveChangesAsync(ct);
        var revokedUtc = DateTime.UtcNow;

        // The disabled user's cached session resolutions must die with the rows above.
        authService.InvalidateUser(userId);

        // Drop account-wide push registrations so the signed-out browsers and phones stop receiving
        // previews, including after a later re-enable. Read after the commit to catch registrations
        // that raced the removal; PushEndpoints takes back any that save later.
        await AuthService.DropPushRegistrationsAsync(db, userId, revokedUtc);
        return Results.NoContent();
    }

    /// <param name="requested">
    /// The page showed a deletion request. When the person has taken it back since, nothing is deleted.
    /// </param>
    internal static async Task<IResult> EraseAccount(
        Guid userId,
        bool? requested,
        ICurrentUserAccessor currentUser,
        AccountEraser eraser,
        IMagicLinkSender sender,
        ILoggerFactory loggers)
    {
        // Not the request's token: closing the page must not undo a deletion, or skip telling the person.
        var outcome = await eraser.EraseAsync(userId, currentUser.UserId, requested == true, CancellationToken.None);
        switch (outcome.Result)
        {
            case AccountEraseResult.NotFound:
                return Results.NotFound(new { message = "Account not found." });
            case AccountEraseResult.Refused:
                return Results.BadRequest(new { error = outcome.Reason });
            case AccountEraseResult.RequestWithdrawn:
                return Results.Conflict(new
                {
                    error = "request_withdrawn",
                    message = "This person took their request back. Nothing was deleted.",
                });
            case AccountEraseResult.AlreadyErased:
                return Results.Ok(new { EmailSent = false, AlreadyDeleted = true });
        }

        var sent = false;
        try
        {
            sent = await sender.SendAccountDeletedAsync(userId, outcome.Email!) == LinkDelivery.Email;
        }
        catch (Exception ex)
        {
            // The type only: the message could repeat the address.
            loggers.CreateLogger(typeof(FriendsEndpoints)).LogWarning(
                "Could not email the person whose account {UserId} was deleted: {Error}", userId, ex.GetType().Name);
        }
        return Results.Ok(new { EmailSent = sent, AlreadyDeleted = false });
    }

    internal static async Task<IResult> CreateGrant(
        Guid userId,
        CreateGrantRequest body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var scope = body.Scope?.ToLowerInvariant() switch
        {
            "album" => (ShareGrantScope?)ShareGrantScope.Album,
            "artist" => ShareGrantScope.Artist,
            "library" => ShareGrantScope.Library,
            _ => null,
        };
        if (scope is null)
            return Results.BadRequest(new { error = "invalid_scope" });

        var artist = body.Artist?.Trim();
        var album = body.Album?.Trim();
        if (scope != ShareGrantScope.Library && string.IsNullOrWhiteSpace(artist))
            return Results.BadRequest(new { error = "artist_required" });
        if (scope == ShareGrantScope.Album && string.IsNullOrWhiteSpace(album))
            return Results.BadRequest(new { error = "album_required" });

        var friend = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId && u.Role == UserRole.Member && !u.IsDisabled, ct);
        if (friend is null)
            return Results.NotFound(new { message = $"Friend with id {userId} not found." });

        // Same key derivation as SharesEndpoints.WhereInAlbumShare (deliberately .ToLower(),
        // matching what the membership predicate translates to in SQL).
        var artistKey = scope == ShareGrantScope.Library ? null : (artist ?? "").ToLower();
        var albumKey = scope == ShareGrantScope.Album ? album!.ToLower() : null;

        // Re-granting the same thing hands back the existing grant instead of stacking rows.
        var existing = await db.LibraryShareGrants.AsNoTracking()
            .FirstOrDefaultAsync(g => g.OwnerUserId == currentUser.UserId
                && g.GranteeUserId == userId
                && g.Scope == scope
                && g.ArtistKey == artistKey
                && g.AlbumKey == albumKey
                && g.RevokedAtUtc == null, ct);
        if (existing is not null)
            return Results.Ok(ToGrantView(existing));

        var grant = new LibraryShareGrant
        {
            OwnerUserId = currentUser.UserId,
            GranteeUserId = userId,
            Scope = scope.Value,
            ArtistKey = artistKey,
            AlbumKey = albumKey,
            ArtistDisplay = scope == ShareGrantScope.Library ? null : artist,
            AlbumDisplay = scope == ShareGrantScope.Album ? album : null,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.LibraryShareGrants.Add(grant);
        await db.SaveChangesAsync(ct);

        return Results.Ok(ToGrantView(grant));
    }

    internal static async Task<IResult> RevokeGrant(
        Guid userId,
        int grantId,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var grant = await db.LibraryShareGrants
            .FirstOrDefaultAsync(g => g.Id == grantId
                && g.OwnerUserId == currentUser.UserId
                && g.GranteeUserId == userId
                && g.RevokedAtUtc == null, ct);
        if (grant is null)
            return Results.NotFound(new { message = $"Grant with id {grantId} not found." });

        grant.RevokedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static object ToGrantView(LibraryShareGrant grant) => new
    {
        grant.Id,
        Scope = grant.Scope.ToString(),
        Artist = grant.ArtistDisplay,
        Album = grant.AlbumDisplay,
        grant.CreatedAtUtc,
    };
}
