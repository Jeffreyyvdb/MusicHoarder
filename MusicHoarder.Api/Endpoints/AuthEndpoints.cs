using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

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

        group.MapGet("/me", (HttpContext ctx, ICurrentUserAccessor accessor) =>
            {
                var user = accessor.User;
                if (user is null)
                    return Results.Json(new { error = "unauthenticated" }, statusCode: 401);
                return Results.Ok(new
                {
                    id = user.Id,
                    email = user.Email,
                    // For display: clients branch on isAdmin and capabilities (see WireRole).
                    role = WireRole.ToWire(user.Role),
                    isAdmin = user.IsAdmin,
                    capabilities = WireRole.ToWire(user.Effective),
                    displayName = user.DisplayName,
                });
            })
            .WithName("AuthMe");

        // Rename-self. Demo and friend sessions never get here (their read-only middlewares
        // block any unsafe method under /api/auth that isn't allowlisted), so in practice this
        // is owner-only.
        group.MapPatch("/me", UpdateMe)
            .WithName("AuthUpdateMe");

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
                    return Results.Json(new { error = "unauthenticated" }, statusCode: 401);

                var accounts = await accountSwitch.ListAccountsAsync(ctx, ct);
                return Results.Ok(new { accounts });
            })
            .WithName("AuthAccounts");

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
                    return Results.Json(new { error = "unauthenticated" }, statusCode: 401);

                var switched = await accountSwitch.SwitchAsync(ctx, body.UserId, ct);
                if (switched is null)
                    return Results.Json(new { error = "account_not_found" }, statusCode: 404);

                return Results.Ok(new { ok = true, user = switched });
            })
            .WithName("AuthSwitchAccount");

        return app;
    }

    internal static async Task<IResult> UpdateMe(
        UpdateMeBody body,
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        CancellationToken ct)
    {
        var current = accessor.User;
        if (current is null)
            return Results.Json(new { error = "unauthenticated" }, statusCode: 401);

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
            capabilities = WireRole.ToWire(
                user.Role == UserRole.Admin ? CapabilityDefaults.All : user.Capabilities),
            displayName = user.DisplayName,
        });
    }

    private static string ResolveFrontendBaseUrl(HttpContext ctx, FrontendOptions opts) =>
        FrontendUrlResolver.Resolve(ctx, opts);
}

/// <summary><paramref name="Client"/> is <c>"app"</c> when a native app asked, so the emailed link
/// lands on the in-browser handoff page instead of consuming the token straight away.</summary>
public sealed record RequestLinkBody(string Email, string? Client = null);
public sealed record ConsumeBody(string Token);
public sealed record SwitchAccountBody(Guid UserId);
public sealed record UpdateMeBody(string? DisplayName);
public sealed record SetupBody(string Email, string Password, string? DisplayName = null);
public sealed record LoginPasswordBody(string Email, string Password);

