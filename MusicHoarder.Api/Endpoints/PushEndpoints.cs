using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Options;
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
    /// <param name="AppAlertCategories">Alert categories the signed-in account can receive in the iOS app. Optional for older clients.</param>
    public sealed record PushConfig(
        bool Enabled,
        string? PublicKey,
        ApnsConfig? Apns,
        IReadOnlyList<string>? AppAlertCategories = null);

    public static class AppAlertCategory
    {
        public const string Releases = "releases";
        public const string Admin = "admin";
    }

    internal static async Task<IResult> GetConfig(
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IVapidKeyStore keys,
        IOptions<WebPushOptions> options,
        IOptions<ApnsOptions> apns,
        IOptions<MusicEnricherOptions> storageOptions,
        CancellationToken ct)
    {
        if (accessor.User is not { } me) return EndpointResults.Unauthenticated();
        var identity = await keys.GetAsync(ct);
        var categories = await EligibleAppAlertCategoriesAsync(me, db, storageOptions.Value.StorageMode, ct);
        return Results.Ok(new PushConfig(
            identity is not null,
            identity?.PublicKey,
            options.Value.Enabled && apns.Value.IsConfigured ? new ApnsConfig(apns.Value.Topic) : null,
            categories));
    }

    internal static async Task<IResult> Subscribe(
        SubscribeRequest body,
        HttpContext http,
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IOptions<WebPushOptions> options,
        CancellationToken ct)
    {
        if (accessor.User is not { } me) return EndpointResults.Unauthenticated();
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

        return await SaveRegistrationAsync(
            db,
            http,
            db.WebPushSubscriptions,
            me.Id,
            PushDispatcher.MaxSubscriptionsPerUser,
            s => s.UserId == me.Id && s.Endpoint == endpoint,
            () => new WebPushSubscription
            {
                UserId = me.Id,
                Endpoint = endpoint!,
                P256dh = p256dh!,
                Auth = auth!,
                CreatedAtUtc = DateTime.UtcNow,
            },
            existing =>
            {
                existing.P256dh = p256dh!;
                existing.Auth = auth!;
            },
            ct);
    }

    internal static async Task<IResult> Unsubscribe(
        UnsubscribeRequest body, ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } me) return EndpointResults.Unauthenticated();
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
        if (accessor.User is not { } me) return EndpointResults.Unauthenticated();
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

        return await SaveRegistrationAsync(
            db,
            http,
            db.ApnsDevices,
            me.Id,
            PushDispatcher.MaxDevicesPerUser,
            d => d.UserId == me.Id && d.Token == token,
            () => new ApnsDevice
            {
                UserId = me.Id,
                Token = token,
                Environment = service,
                CreatedAtUtc = DateTime.UtcNow,
            },
            existing => existing.Environment = service,
            ct);
    }

    internal static async Task<IResult> RemoveDevice(
        RemoveDeviceRequest body, ICurrentUserAccessor accessor, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (accessor.User is not { } me) return EndpointResults.Unauthenticated();
        if (ApnsDeviceToken.Normalize(body.Token) is not { } token) return Results.NoContent();

        var rows = await db.ApnsDevices.Where(d => d.UserId == me.Id && d.Token == token).ToListAsync(ct);
        db.ApnsDevices.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    internal static async Task<IResult> SendTest(
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        IOptions<MusicEnricherOptions> storageOptions,
        IPushDispatcher dispatcher,
        PushTestLimiter limiter,
        CancellationToken ct)
    {
        if (accessor.User is not { } me) return EndpointResults.Unauthenticated();
        if (!limiter.TryAcquire(me.Id))
            return Results.Json(
                new { error = "push_test_rate_limited", message = "Too many test notifications. Wait a moment before trying again." },
                statusCode: StatusCodes.Status429TooManyRequests);

        var categories = await EligibleAppAlertCategoriesAsync(me, db, storageOptions.Value.StorageMode, ct);
        var result = await dispatcher.SendAsync(
            new PushNotification(
                "test",
                me.Id,
                "Notifications are on",
                "You’ll hear from MusicHoarder here when someone sends you a message.",
                "/chats",
                "test",
                TimeSpan.FromMinutes(10),
                Urgent: true)
            {
                AppBody = TestAppBody(categories),
                AppUrl = "/overview",
            },
            ct);
        return Results.Ok(new { Subscriptions = result.Targets, result.Delivered });
    }

    internal static async Task<IReadOnlyList<string>> EligibleAppAlertCategoriesAsync(
        CurrentUser user,
        MusicHoarderDbContext db,
        StorageMode storageMode,
        CancellationToken ct)
    {
        var categories = new List<string>(2);
        if (await DownloadOwners.IsEligibleAsync(db, storageMode, user.Id, ct))
            categories.Add(AppAlertCategory.Releases);
        if (user.IsAdmin)
            categories.Add(AppAlertCategory.Admin);
        return categories;
    }

    private static string TestAppBody(IReadOnlyList<string> categories)
    {
        var hasReleases = categories.Contains(AppAlertCategory.Releases);
        var hasAdmin = categories.Contains(AppAlertCategory.Admin);
        return (hasAdmin, hasReleases) switch
        {
            (true, true) => "You’ll hear from MusicHoarder here about account alerts and new releases from artists you follow on the web.",
            (true, false) => "You’ll hear from MusicHoarder here about account deletion requests and server alerts.",
            (false, true) => "You’ll hear from MusicHoarder here when an artist you follow on the web releases something.",
            (false, false) => "Notifications are on for this device.",
        };
    }

    private static async Task<IResult> SaveRegistrationAsync<T>(
        MusicHoarderDbContext db,
        HttpContext http,
        DbSet<T> set,
        Guid userId,
        int maxPerUser,
        Expression<Func<T, bool>> lookup,
        Func<T> create,
        Action<T> update,
        CancellationToken ct) where T : class, IPushTarget
    {
        var existing = await set.FirstOrDefaultAsync(lookup, ct);
        T? added = null;
        if (existing is null)
        {
            var currentCount = await set.CountAsync(x => x.UserId == userId, ct);
            if (currentCount >= maxPerUser)
            {
                var toEvict = await set
                    .Where(x => x.UserId == userId)
                    .OrderBy(x => x.LastDeliveredAtUtc ?? x.CreatedAtUtc)
                    .ThenBy(x => x.Id)
                    .Take(currentCount - maxPerUser + 1)
                    .ToListAsync(ct);
                set.RemoveRange(toEvict);
            }

            added = set.Add(create()).Entity;
        }
        else
        {
            update(existing);
            existing.FailureCount = 0;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same browser or app saved it twice at once; the other request's row stands.
            added = null;
        }

        // Not cancellable once the row is in: a client that goes away now must not leave a
        // registration behind for a session that was revoked meanwhile.
        if (!await SessionStillActiveAsync(db, http, CancellationToken.None))
        {
            if (added is not null) await TakeBackAsync(db, added, CancellationToken.None);
            return EndpointResults.Unauthenticated();
        }
        return Results.NoContent();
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
}
