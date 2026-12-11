using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Notifications: hand out what a browser (Web Push: the instance's VAPID key) or the iPhone app
/// (APNs: the bundle id the server pushes to) needs to register, and keep each account's
/// subscriptions and devices. What gets sent is decided elsewhere (<see cref="Chat.ChatPushService"/>),
/// and how by <see cref="IPushDispatcher"/>. Non-demo accounts only; a member may manage their own
/// registrations, and nothing here takes a user id from the request.
/// </summary>
public static class PushEndpoints
{
    public static IEndpointRouteBuilder MapPushEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/push").WithTags("Push");

        group.MapGet("/config", GetConfig)
            .WithName("GetPushConfig")
            .WithSummary("Whether notifications are available, the VAPID public key a browser subscribes with, and the app the server can push to.")
            .RequireNonDemo();

        group.MapPost("/subscriptions", Subscribe)
            .WithName("SavePushSubscription")
            .WithSummary("Save this browser's push subscription for the caller (idempotent per endpoint).")
            .RequireNonDemo();

        group.MapPost("/unsubscribe", Unsubscribe)
            .WithName("RemovePushSubscription")
            .WithSummary("Forget this browser's subscription for the caller.")
            .RequireNonDemo();

        group.MapPost("/devices", RegisterDevice)
            .WithName("SavePushDevice")
            .WithSummary("Save the iPhone app's push token for the caller (idempotent per token).")
            .RequireNonDemo();

        group.MapPost("/devices/remove", RemoveDevice)
            .WithName("RemovePushDevice")
            .WithSummary("Forget the iPhone app's push token for the caller.")
            .RequireNonDemo();

        group.MapPost("/test", SendTest)
            .WithName("SendTestPush")
            .WithSummary("Send a test notification to the caller's subscribed browsers and apps.")
            .RequireNonDemo();

        return app;
    }

    public sealed record PushKeys(string? P256dh, string? Auth);

    /// <summary>The shape of <c>PushSubscription.toJSON()</c> in the browser.</summary>
    /// <param name="UserId">The account the page meant to save it for (see <see cref="WrongAccount"/>).</param>
    public sealed record SubscribeRequest(string? Endpoint, PushKeys? Keys, Guid? UserId = null);

    public sealed record UnsubscribeRequest(string? Endpoint);

    /// <summary>What the app's <c>Push</c> plugin reports after registering with APNs.</summary>
    /// <param name="Environment"><c>production</c> or <c>development</c> (a build run from Xcode).</param>
    /// <param name="UserId">The account the page meant to save it for (see <see cref="WrongAccount"/>).</param>
    public sealed record RegisterDeviceRequest(string? Token, string? Environment, string? BundleId, Guid? UserId = null);

    public sealed record RemoveDeviceRequest(string? Token);

    /// <summary>The app the server can push to.</summary>
    public sealed record ApnsConfig(string BundleId);

    /// <param name="Apns">Null when the server cannot push to any app.</param>
    public sealed record PushConfig(bool Enabled, string? PublicKey, ApnsConfig? Apns);

    internal static async Task<IResult> GetConfig(
        IVapidKeyStore keys, IOptions<WebPushOptions> options, IOptions<ApnsOptions> apns, CancellationToken ct)
    {
        var identity = await keys.GetAsync(ct);
        return Results.Ok(new PushConfig(
            identity is not null,
            identity?.PublicKey,
            options.Value.Enabled && apns.Value.IsConfigured ? new ApnsConfig(apns.Value.Topic) : null));
    }

    internal static async Task<IResult> Subscribe(
        SubscribeRequest body,
        HttpContext http,
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IOptions<WebPushOptions> options,
        CancellationToken ct)
    {
        if (accessor.User is not { } me) return Unauthenticated();
        if (body.UserId is { } meant && meant != me.Id) return WrongAccount();
        if (!options.Value.Enabled)
            return Results.Json(new { error = "push_disabled", message = "Notifications are switched off on this server." }, statusCode: 409);

        var endpoint = body.Endpoint?.Trim();
        var p256dh = body.Keys?.P256dh?.Trim();
        var auth = body.Keys?.Auth?.Trim();
        if (!WebPushSender.IsAllowedEndpoint(endpoint))
            return Results.BadRequest(new { error = "unsupported_push_service", message = "This browser's push service is not supported." });
        if (!WebPushCrypto.IsValidSubscriptionKeys(p256dh, auth))
            return Results.BadRequest(new { error = "invalid_subscription", message = "The subscription is missing valid keys." });

        var existing = await db.WebPushSubscriptions.FirstOrDefaultAsync(s => s.UserId == me.Id && s.Endpoint == endpoint, ct);
        WebPushSubscription? added = null;
        if (existing is null)
        {
            var currentCount = await db.WebPushSubscriptions.CountAsync(s => s.UserId == me.Id, ct);
            if (currentCount >= PushDispatcher.MaxSubscriptionsPerUser)
            {
                var toEvict = await db.WebPushSubscriptions
                    .Where(s => s.UserId == me.Id)
                    .OrderBy(s => s.LastDeliveredAtUtc ?? s.CreatedAtUtc)
                    .ThenBy(s => s.Id)
                    .Take(currentCount - PushDispatcher.MaxSubscriptionsPerUser + 1)
                    .ToListAsync(ct);
                db.WebPushSubscriptions.RemoveRange(toEvict);
            }

            added = db.WebPushSubscriptions.Add(new WebPushSubscription
            {
                UserId = me.Id,
                Endpoint = endpoint!,
                P256dh = p256dh!,
                Auth = auth!,
                CreatedAtUtc = DateTime.UtcNow,
            }).Entity;
        }
        else
        {
            existing.P256dh = p256dh!;
            existing.Auth = auth!;
            existing.FailureCount = 0;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // The same browser saved it twice at once; the other request's row stands.
            added = null;
        }

        // Not cancellable once the row is in: a client that goes away now must not leave a
        // registration behind for a session that was revoked meanwhile.
        if (!await SessionStillActiveAsync(db, http, CancellationToken.None))
        {
            if (added is not null) await TakeBackAsync(db, added, CancellationToken.None);
            return Unauthenticated();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> Unsubscribe(
        UnsubscribeRequest body, ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } me) return Unauthenticated();
        var endpoint = body.Endpoint?.Trim();
        if (string.IsNullOrEmpty(endpoint)) return Results.NoContent();

        var rows = await db.WebPushSubscriptions.Where(s => s.UserId == me.Id && s.Endpoint == endpoint).ToListAsync(ct);
        db.WebPushSubscriptions.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    internal static async Task<IResult> RegisterDevice(
        RegisterDeviceRequest body,
        HttpContext http,
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IOptions<WebPushOptions> options,
        IOptions<ApnsOptions> apns,
        CancellationToken ct)
    {
        if (accessor.User is not { } me) return Unauthenticated();
        if (!options.Value.Enabled)
            return Results.Json(new { error = "push_disabled", message = "Notifications are switched off on this server." }, statusCode: 409);
        if (!apns.Value.IsConfigured)
            return Results.Json(new { error = "apns_unavailable", message = "This server is not set up to notify the app." }, statusCode: 409);
        if (body.UserId is { } meant && meant != me.Id) return WrongAccount();

        // APNs delivers to the app its key and bundle id name, and to no other: a token from an
        // app built under another id could never be delivered to.
        if (!string.Equals(body.BundleId?.Trim(), apns.Value.Topic, StringComparison.Ordinal))
            return Results.Json(new { error = "apns_other_app", message = "This server sends notifications to a different build of the app." }, statusCode: 409);

        ApnsEnvironment? environment = body.Environment?.Trim() switch
        {
            "production" => ApnsEnvironment.Production,
            "development" => ApnsEnvironment.Development,
            _ => null,
        };
        if (ApnsDeviceToken.Normalize(body.Token) is not { } token || environment is not { } service)
            return Results.BadRequest(new { error = "invalid_device", message = "The app's notification token is not valid." });

        var existing = await db.ApnsDevices.FirstOrDefaultAsync(d => d.UserId == me.Id && d.Token == token, ct);
        ApnsDevice? added = null;
        if (existing is null)
        {
            var currentCount = await db.ApnsDevices.CountAsync(d => d.UserId == me.Id, ct);
            if (currentCount >= PushDispatcher.MaxDevicesPerUser)
            {
                var toEvict = await db.ApnsDevices
                    .Where(d => d.UserId == me.Id)
                    .OrderBy(d => d.LastDeliveredAtUtc ?? d.CreatedAtUtc)
                    .ThenBy(d => d.Id)
                    .Take(currentCount - PushDispatcher.MaxDevicesPerUser + 1)
                    .ToListAsync(ct);
                db.ApnsDevices.RemoveRange(toEvict);
            }

            added = db.ApnsDevices.Add(new ApnsDevice
            {
                UserId = me.Id,
                Token = token,
                Environment = service,
                CreatedAtUtc = DateTime.UtcNow,
            }).Entity;
        }
        else
        {
            existing.Environment = service;
            existing.FailureCount = 0;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // The same app saved it twice at once; the other request's row stands.
            added = null;
        }

        // Not cancellable once the row is in: a client that goes away now must not leave a
        // registration behind for a session that was revoked meanwhile.
        if (!await SessionStillActiveAsync(db, http, CancellationToken.None))
        {
            if (added is not null) await TakeBackAsync(db, added, CancellationToken.None);
            return Unauthenticated();
        }
        return Results.NoContent();
    }

    internal static async Task<IResult> RemoveDevice(
        RemoveDeviceRequest body, ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } me) return Unauthenticated();
        if (ApnsDeviceToken.Normalize(body.Token) is not { } token) return Results.NoContent();

        var rows = await db.ApnsDevices.Where(d => d.UserId == me.Id && d.Token == token).ToListAsync(ct);
        db.ApnsDevices.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    internal static async Task<IResult> SendTest(
        ICurrentUserAccessor accessor, IPushDispatcher dispatcher, PushTestLimiter limiter, CancellationToken ct)
    {
        if (accessor.User is not { } me) return Unauthenticated();
        if (!limiter.TryAcquire(me.Id))
            return Results.Json(
                new { error = "push_test_rate_limited", message = "Too many test notifications. Wait a moment before trying again." },
                statusCode: StatusCodes.Status429TooManyRequests);

        var result = await dispatcher.SendAsync(
            new PushNotification(
                "test",
                me.Id,
                "Notifications are on",
                "You’ll hear from MusicHoarder here when someone sends you a message.",
                "/chats",
                "test",
                TimeSpan.FromMinutes(10),
                Urgent: true),
            ct);
        return Results.Ok(new { Subscriptions = result.Targets, result.Delivered });
    }

    /// <summary>
    /// Whether the session this request came in on still stands, read from the database after the
    /// registration was saved. Signing out everywhere reads the account's registrations again once
    /// its revocation is committed (<see cref="AuthService.RevokeAsync"/>), so a registration either
    /// saved in time to be read and removed there, or saved late enough to see its session revoked
    /// here and take its own row back. The cached session the request was let in with cannot
    /// answer this: it predates the revocation.
    /// </summary>
    private static async Task<bool> SessionStillActiveAsync(MusicHoarderDbContext db, HttpContext http, CancellationToken ct)
    {
        if (http.Items[AuthenticationMiddleware.SessionIdItemKey] is not Guid sessionId) return true;
        var nowUtc = DateTime.UtcNow;
        return await db.Sessions.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.RevokedAtUtc == null && s.ExpiresAtUtc > nowUtc, ct);
    }

    /// <summary>
    /// Delete the row this request inserted, and only that one: a row it merely refreshed was
    /// there before the revocation, so signing out everywhere read and removed it itself, and the
    /// same browser or app may have registered again since on a new sign-in. Gone already is fine.
    /// </summary>
    private static async Task TakeBackAsync(MusicHoarderDbContext db, object added, CancellationToken ct)
    {
        db.Remove(added);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Signing out everywhere removed it first.
        }
    }

    /// <summary>
    /// The page asked to save this for another account than the one signed in now: the account
    /// was switched while the page was registering, and the new one never turned notifications on
    /// here.
    /// </summary>
    private static IResult WrongAccount() =>
        Results.Json(new { error = "account_changed", message = "The signed-in account changed. Turn notifications on again for this one." }, statusCode: 409);

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };

    private static IResult Unauthenticated() =>
        Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);
}
