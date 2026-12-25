using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth")
            .AddEndpointFilter<RefuseCrossSitePostFilter>();

        group.MapGet("/setup-status", async (
                IAuthService authService,
                CancellationToken ct) =>
            {
                var status = await authService.GetSetupStatusAsync(ct);
                return Results.Ok(new
                {
                    setupRequired = status.SetupRequired,
                    passwordLoginEnabled = status.PasswordLoginEnabled,
                });
            })
            .WithName("AuthSetupStatus");

        group.MapPost("/setup", async (
                SetupBody body,
                HttpContext ctx,
                IAuthService authService,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                var result = await authService.CompleteInitialSetupAsync(
                    body.Email,
                    body.DisplayName,
                    body.Password,
                    ctx.Connection.RemoteIpAddress?.ToString(),
                    ctx.Request.Headers.UserAgent.ToString(),
                    ct);

                switch (result.Status)
                {
                    case InitialSetupStatus.Succeeded:
                        await accountSwitch.SignInAsync(ctx, result.Session!, ct);
                        return Results.Ok(new { ok = true });
                    case InitialSetupStatus.AlreadyCompleted:
                        return Results.Json(new { error = "setup_already_completed" }, statusCode: 409);
                    case InitialSetupStatus.InvalidEmail:
                        return Results.BadRequest(new { error = "invalid_email" });
                    case InitialSetupStatus.EmailInUse:
                        return Results.BadRequest(new { error = "email_in_use" });
                    case InitialSetupStatus.DisplayNameTooLong:
                        return Results.BadRequest(new { error = "display_name_too_long" });
                    case InitialSetupStatus.PasswordTooShort:
                        return Results.BadRequest(new { error = "password_too_short" });
                    case InitialSetupStatus.PasswordTooLong:
                        return Results.BadRequest(new { error = "password_too_long" });
                    default:
                        return Results.BadRequest(new { error = "setup_failed" });
                }
            })
            .WithName("AuthSetup");

        group.MapPost("/login-password", async (
                LoginPasswordBody body,
                HttpContext ctx,
                IAuthService authService,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                var result = await authService.LoginWithPasswordAsync(
                    body.Email,
                    body.Password,
                    ctx.Connection.RemoteIpAddress?.ToString(),
                    ctx.Request.Headers.UserAgent.ToString(),
                    ct);

                switch (result.Status)
                {
                    case PasswordLoginStatus.Succeeded:
                        await accountSwitch.SignInAsync(ctx, result.Session!, ct);
                        return Results.Ok(new { ok = true });
                    case PasswordLoginStatus.RateLimited:
                        if (result.RetryAfterSeconds is > 0)
                            ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
                    default:
                        return Results.Json(new { error = "invalid_credentials" }, statusCode: 401);
                }
            })
            .WithName("AuthLoginPassword");

        group.MapPost("/request-link", async (
                RequestLinkBody body,
                HttpContext ctx,
                IAuthService authService,
                IMagicLinkSender magicLinkSender,
                IOptions<FrontendOptions> frontendOptions,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Email))
                    return Results.BadRequest(new { error = "email_required" });

                var frontendBase = ResolveFrontendBaseUrl(ctx, frontendOptions.Value);
                if (string.IsNullOrEmpty(frontendBase))
                    return Results.Json(new { error = "frontend_base_url_not_configured" }, statusCode: 500);

                try
                {
                    var result = await authService.RequestLinkAsync(
                        body.Email,
                        frontendBase,
                        body.Client,
                        ctx.Connection.RemoteIpAddress?.ToString(),
                        ctx.Request.Headers.UserAgent.ToString(),
                        ct);

                    // 200 OK whether or not the email exists, to avoid user enumeration. In dev,
                    // include the link directly for click-through. magicLinkInLogs is config-level
                    // (identical for known and unknown emails), so returning it stays
                    // enumeration-safe; the raw link itself remains Development-only — never ship
                    // it in Production responses.
                    return Results.Ok(new
                    {
                        ok = true,
                        magicLinkUrl = result?.DevMagicLinkUrl,
                        magicLinkInLogs = magicLinkSender.IsConsoleFallback,
                    });
                }
                catch (Exception)
                {
                    return Results.Json(new { error = "send_failed" }, statusCode: 503);
                }
            })
            .WithName("AuthRequestLink");

        group.MapPost("/consume", async (
                ConsumeBody body,
                HttpContext ctx,
                IAuthService authService,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Token))
                    return Results.BadRequest(new { error = "token_required" });

                var session = await authService.ConsumeLinkAsync(
                    body.Token,
                    ctx.Connection.RemoteIpAddress?.ToString(),
                    ctx.Request.Headers.UserAgent.ToString(),
                    ct);
                if (session is null)
                    return Results.Json(new { error = "invalid_token" }, statusCode: 400);

                await accountSwitch.SignInAsync(ctx, session, ct);
                return Results.Ok(new { ok = true });
            })
            .WithName("AuthConsume");

        group.MapPost("/demo-login", async (
                HttpContext ctx,
                IAuthService authService,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                var session = await authService.StartDemoSessionAsync(
                    ctx.Connection.RemoteIpAddress?.ToString(),
                    ctx.Request.Headers.UserAgent.ToString(),
                    ct);
                if (session is null)
                    return Results.Json(new { error = "demo_unavailable" }, statusCode: 503);

                await accountSwitch.SignInAsync(ctx, session, ct);
                return Results.Ok(new { ok = true });
            })
            .WithName("AuthDemoLogin");

        group.MapGet("/me", GetMe)
            .WithName("AuthMe");

        // Rename-self. Demo and friend sessions never get here (their read-only middlewares
        // block any unsafe method under /api/auth that isn't allowlisted), so in practice this
        // is owner-only.
        group.MapPatch("/me", UpdateMe)
            .WithName("AuthUpdateMe");

        group.MapPut("/password", UpdatePassword)
            .WithName("AuthUpdatePassword");

        group.MapDelete("/password", RemovePassword)
            .WithName("AuthRemovePassword");

        group.MapPost("/logout", async (
                bool? all,
                HttpContext ctx,
                ISessionCookieService cookieService,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                // The account switcher revokes the active session and falls back to the newest
                // parked account, if any.
                if (ctx.Request.Cookies.TryGetValue(cookieService.CookieName, out var cookie) && !string.IsNullOrEmpty(cookie))
                {
                    var outcome = await accountSwitch.LogoutAsync(ctx, allForActiveUser: all == true, ct);
                    return Results.Ok(new { ok = true, fallback = outcome.Fallback });
                }

                cookieService.Clear(ctx);
                return Results.Ok(new { ok = true, fallback = (AccountView?)null });
            })
            .WithName("AuthLogout");

        group.MapGet("/accounts", async (
                HttpContext ctx,
                ICurrentUserAccessor accessor,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                if (accessor.User is null)
                    return EndpointResults.Unauthenticated();

                var accounts = await accountSwitch.ListAccountsAsync(ctx, ct);
                return Results.Ok(new { accounts });
            })
            .WithName("AuthAccounts");

        group.MapGet("/deleted-accounts", GetDeletedAccounts)
            .WithName("AuthDeletedAccounts")
            .WithSummary("Which of the given accounts have been deleted.");

        // CSRF posture matches /logout: SameSite=Lax withholds the cookies on cross-site POSTs,
        // and a forged switch could only shuffle between sessions already present in the victim's
        // own browser — possession of the HttpOnly alts cookie is the credential, no session is
        // ever minted here.
        group.MapPost("/switch", async (
                SwitchAccountBody body,
                HttpContext ctx,
                ICurrentUserAccessor accessor,
                IAccountSwitchService accountSwitch,
                CancellationToken ct) =>
            {
                if (accessor.User is null)
                    return EndpointResults.Unauthenticated();

                var switched = await accountSwitch.SwitchAsync(ctx, body.UserId, ct);
                if (switched is null)
                    return Results.Json(new { error = "account_not_found" }, statusCode: 404);

                return Results.Ok(new { ok = true, user = switched });
            })
            .WithName("AuthSwitchAccount");

        group.MapPost("/pairing/create", CreatePairingToken)
            .WithName("AuthPairingCreate");

        group.MapPost("/pairing/exchange", ExchangePairingToken)
            .WithName("AuthPairingExchange");

        group.MapPost("/quick-connect/initiate", InitiateQuickConnect)
            .WithName("AuthQuickConnectInitiate");

        group.MapPost("/quick-connect/poll", PollQuickConnect)
            .WithName("AuthQuickConnectPoll");

        group.MapPost("/quick-connect/approve", RespondQuickConnect)
            .WithName("AuthQuickConnectApprove");

        return app;
    }

    /// <summary>More accounts than one phone keeps music for.</summary>
    internal const int MaxDeletedAccountIds = 20;

    /// <summary>
    /// Lets a phone find out whose offline songs to remove. Anonymous on purpose: its sign-in may have expired
    /// long ago. An account's id is random and says nothing about the person, and the answer names only the
    /// deleted ones: an id that never existed looks the same as one in use.
    /// </summary>
    internal static async Task<IResult> GetDeletedAccounts(
        [FromQuery] Guid[] id, MusicHoarderDbContext db, HttpContext ctx, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (id.Length > MaxDeletedAccountIds) return Results.BadRequest(new { error = "too_many_accounts" });
        var accountIds = await db.Users.AsNoTracking()
            .Where(u => id.Contains(u.Id) && u.DeletedAtUtc != null)
            .Select(u => u.Id)
            .ToListAsync(ct);
        return Results.Ok(new { accountIds });
    }

    internal static IResult GetMe(ICurrentUserAccessor accessor, IMagicLinkSender magicLinkSender, IOptions<MusicEnricherOptions> options)
    {
        var user = accessor.User;
        if (user is null)
            return EndpointResults.Unauthenticated();
        return Results.Ok(new
        {
            id = user.Id,
            email = user.Email,
            // For display: clients branch on isAdmin and capabilities (see WireRole).
            role = WireRole.ToWire(user.Role),
            isAdmin = user.IsAdmin,
            capabilities = WireRole.ToWire(MemberRequests.Offered(user.Effective, options.Value.StorageMode, user.Id)),
            displayName = user.DisplayName,
            hasPassword = user.HasPassword,
            emailDeliveryConfigured = !magicLinkSender.IsConsoleFallback,
            downloadsEnabled = options.Value.EnableDownloads,
        });
    }

    internal static async Task<IResult> UpdatePassword(
        UpdatePasswordBody body,
        HttpContext ctx,
        ICurrentUserAccessor accessor,
        IAuthService authService,
        CancellationToken ct)
    {
        var current = accessor.User;
        if (current is null)
            return EndpointResults.Unauthenticated();
        if (current.IsDemo)
            return Results.Json(new { error = "demo_read_only" }, statusCode: 403);

        var result = await authService.SetPasswordAsync(
            current.Id,
            body.CurrentPassword,
            body.NewPassword,
            body.RevokeOtherSessions,
            CurrentSessionId(ctx),
            ct);

        switch (result.Status)
        {
            case UpdatePasswordStatus.Succeeded:
                return Results.Ok(new
                {
                    ok = true,
                    hasPassword = true,
                    revokedOtherSessions = result.RevokedOtherSessions,
                });
            case UpdatePasswordStatus.CurrentPasswordRequired:
                return Results.BadRequest(new { error = "current_password_required" });
            case UpdatePasswordStatus.InvalidCurrentPassword:
                return Results.Json(new { error = "invalid_current_password" }, statusCode: 401);
            case UpdatePasswordStatus.RateLimited:
                if (result.RetryAfterSeconds is > 0)
                    ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
            case UpdatePasswordStatus.PasswordTooShort:
                return Results.BadRequest(new { error = "password_too_short" });
            case UpdatePasswordStatus.PasswordTooLong:
                return Results.BadRequest(new { error = "password_too_long" });
            default:
                return Results.Json(new { error = "user_unavailable" }, statusCode: 403);
        }
    }

    private static Guid? CurrentSessionId(HttpContext ctx) =>
        ctx.Items.TryGetValue(AuthenticationMiddleware.SessionIdItemKey, out var sid) && sid is Guid id ? id : null;

    internal static async Task<IResult> RemovePassword(
        [FromBody] RemovePasswordBody? body,
        HttpContext ctx,
        ICurrentUserAccessor accessor,
        IAuthService authService,
        CancellationToken ct)
    {
        var current = accessor.User;
        if (current is null)
            return EndpointResults.Unauthenticated();
        if (current.IsDemo)
            return Results.Json(new { error = "demo_read_only" }, statusCode: 403);

        var result = await authService.RemovePasswordAsync(current.Id, body?.CurrentPassword, CurrentSessionId(ctx), ct);
        if (result.RetryAfterSeconds is > 0)
            ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return result.Status switch
        {
            RemovePasswordStatus.Succeeded => Results.Ok(new { ok = true, hasPassword = false }),
            RemovePasswordStatus.NoFallbackMethod => Results.Json(new { error = "no_fallback_signin_method" }, statusCode: 409),
            RemovePasswordStatus.CurrentPasswordRequired => Results.BadRequest(new { error = "current_password_required" }),
            RemovePasswordStatus.InvalidCurrentPassword => Results.Json(new { error = "invalid_current_password" }, statusCode: 401),
            RemovePasswordStatus.RateLimited => Results.Json(new { error = "too_many_attempts" }, statusCode: 429),
            _ => Results.Json(new { error = "user_unavailable" }, statusCode: 403),
        };
    }

    internal static async Task<IResult> UpdateMe(
        UpdateMeBody body,
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> options,
        CancellationToken ct)
    {
        var current = accessor.User;
        if (current is null)
            return EndpointResults.Unauthenticated();

        // Empty folds to null — the UI falls back to the email in that case.
        var displayName = body.DisplayName?.Trim();
        if (string.IsNullOrEmpty(displayName))
            displayName = null;
        if (displayName is { Length: > 100 })
            return Results.BadRequest(new { error = "display_name_too_long" });

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == current.Id, ct);
        if (user is null || user.IsDisabled)
            return Results.Json(new { error = "user_unavailable" }, statusCode: 403);

        user.DisplayName = displayName;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            id = user.Id,
            email = user.Email,
            role = WireRole.ToWire(user.Role),
            isAdmin = user.Role == UserRole.Admin,
            capabilities = WireRole.ToWire(MemberRequests.Offered(
                CapabilityDefaults.Effective(user.Role, user.Capabilities), options.Value.StorageMode, user.Id)),
            displayName = user.DisplayName,
            hasPassword = !string.IsNullOrEmpty(user.PasswordHash),
        });
    }

    private static string ResolveFrontendBaseUrl(HttpContext ctx, FrontendOptions opts) =>
        FrontendUrlResolver.Resolve(ctx, opts);

    internal static async Task<IResult> CreatePairingToken(
        HttpContext ctx,
        ICurrentUserAccessor accessor,
        IAuthService authService,
        IOptions<FrontendOptions> frontendOptions,
        CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var current = accessor.User;
        if (current is null)
            return EndpointResults.Unauthenticated();
        if (current.IsDemo)
            return Results.Json(new { error = "demo_read_only" }, statusCode: 403);

        var frontendBase = ResolveFrontendBaseUrl(ctx, frontendOptions.Value);
        if (string.IsNullOrEmpty(frontendBase))
            return Results.Json(new { error = "frontend_base_url_not_configured" }, statusCode: 500);

        var result = await authService.CreatePairingTokenAsync(
            current.Id,
            frontendBase,
            ctx.Connection.RemoteIpAddress?.ToString(),
            ctx.Request.Headers.UserAgent.ToString(),
            ct);

        switch (result.Status)
        {
            case PairingTokenCreateStatus.Succeeded:
                var pairUrl = $"musichoarder://pair?url={Uri.EscapeDataString(result.Origin!)}&token={Uri.EscapeDataString(result.RawToken!)}";
                return Results.Ok(new
                {
                    ok = true,
                    token = result.RawToken,
                    origin = result.Origin,
                    pairUrl,
                    expiresAtUtc = result.ExpiresAtUtc,
                    ttlSeconds = result.TtlSeconds,
                });
            case PairingTokenCreateStatus.RateLimited:
                if (result.RetryAfterSeconds is > 0)
                    ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
            case PairingTokenCreateStatus.InvalidOrigin:
                return Results.Json(new { error = "frontend_base_url_not_configured" }, statusCode: 500);
            default:
                return Results.Json(new { error = "user_unavailable" }, statusCode: 403);
        }
    }

    internal static async Task<IResult> ExchangePairingToken(
        PairingExchangeBody body,
        HttpContext ctx,
        IAuthService authService,
        IAccountSwitchService accountSwitch,
        IOptions<FrontendOptions> frontendOptions,
        CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(body.Token))
            return Results.BadRequest(new { error = "token_required" });

        var configuredOrigin = ResolveFrontendBaseUrl(ctx, frontendOptions.Value);
        var expectedOrigin = string.IsNullOrEmpty(configuredOrigin) ? null : configuredOrigin;
        var result = await authService.ExchangePairingTokenAsync(
            body.Token,
            expectedOrigin,
            ctx.Connection.RemoteIpAddress?.ToString(),
            ctx.Request.Headers.UserAgent.ToString(),
            ct);

        switch (result.Status)
        {
            case PairingExchangeStatus.Succeeded:
                await accountSwitch.SignInAsync(ctx, result.Session!, ct);
                return Results.Ok(new { ok = true });
            case PairingExchangeStatus.RateLimited:
                if (result.RetryAfterSeconds is > 0)
                    ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
            default:
                return Results.Json(new { error = "invalid_token" }, statusCode: 400);
        }
    }

    internal static async Task<IResult> InitiateQuickConnect(
        HttpContext ctx,
        IAuthService authService,
        CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var result = await authService.InitiateQuickConnectAsync(
            ctx.Connection.RemoteIpAddress?.ToString(),
            ctx.Request.Headers.UserAgent.ToString(),
            ct);

        if (result.Status == QuickConnectInitiateStatus.RateLimited)
        {
            if (result.RetryAfterSeconds is > 0)
                ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
        }

        return Results.Ok(new
        {
            ok = true,
            code = result.Code,
            secret = result.Secret,
            expiresAtUtc = result.ExpiresAtUtc,
            ttlSeconds = result.TtlSeconds,
        });
    }

    internal static async Task<IResult> PollQuickConnect(
        QuickConnectPollBody body,
        HttpContext ctx,
        IAuthService authService,
        IAccountSwitchService accountSwitch,
        CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(body.Secret))
            return Results.BadRequest(new { error = "secret_required" });

        var result = await authService.PollQuickConnectAsync(
            body.Secret,
            ctx.Connection.RemoteIpAddress?.ToString(),
            ctx.Request.Headers.UserAgent.ToString(),
            ct);

        switch (result.Status)
        {
            case QuickConnectPollStatus.Pending:
                return Results.Ok(new
                {
                    status = "pending",
                    expiresAtUtc = result.ExpiresAtUtc,
                });
            case QuickConnectPollStatus.Approved:
                await accountSwitch.SignInAsync(ctx, result.Session!, ct);
                return Results.Ok(new
                {
                    status = "approved",
                    ok = true,
                });
            case QuickConnectPollStatus.Denied:
                return Results.Json(new { status = "denied", error = "quick_connect_denied" }, statusCode: 403);
            case QuickConnectPollStatus.RateLimited:
                if (result.RetryAfterSeconds is > 0)
                    ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
            default:
                return Results.Json(new { status = "expired", error = "invalid_or_expired_code" }, statusCode: 400);
        }
    }

    internal static async Task<IResult> RespondQuickConnect(
        QuickConnectApproveBody body,
        HttpContext ctx,
        ICurrentUserAccessor accessor,
        IAuthService authService,
        CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var current = accessor.User;
        if (current is null)
            return EndpointResults.Unauthenticated();
        if (current.IsDemo)
            return Results.Json(new { error = "demo_read_only" }, statusCode: 403);

        if (string.IsNullOrWhiteSpace(body.Code))
            return Results.BadRequest(new { error = "code_required" });

        var result = await authService.RespondQuickConnectAsync(
            current.Id,
            body.Code,
            body.Approve,
            ctx.Connection.RemoteIpAddress?.ToString(),
            ct);

        switch (result.Status)
        {
            case QuickConnectDecisionStatus.Approved:
                return Results.Ok(new { ok = true, status = "approved" });
            case QuickConnectDecisionStatus.Denied:
                return Results.Ok(new { ok = true, status = "denied" });
            case QuickConnectDecisionStatus.RateLimited:
                if (result.RetryAfterSeconds is > 0)
                    ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { error = "too_many_attempts" }, statusCode: 429);
            case QuickConnectDecisionStatus.UserUnavailable:
                return Results.Json(new { error = "user_unavailable" }, statusCode: 403);
            default:
                return Results.Json(new { error = "invalid_or_expired_code" }, statusCode: 400);
        }
    }
}

/// <summary><paramref name="Client"/> is <c>"app"</c> when a native app asked, so the emailed link
/// lands on the in-browser handoff page instead of consuming the token straight away.</summary>
public sealed record RequestLinkBody(string Email, string? Client = null);
public sealed record ConsumeBody(string Token);
public sealed record SwitchAccountBody(Guid UserId);
public sealed record UpdateMeBody(string? DisplayName);
public sealed record SetupBody(string Email, string Password, string? DisplayName = null);
public sealed record LoginPasswordBody(string Email, string Password);
public sealed record RemovePasswordBody(string? CurrentPassword);

public sealed record UpdatePasswordBody(string? CurrentPassword, string NewPassword, bool RevokeOtherSessions = false);
public sealed record PairingExchangeBody(string Token);
public sealed record QuickConnectPollBody(string Secret);
public sealed record QuickConnectApproveBody(string Code, bool Approve = true);

