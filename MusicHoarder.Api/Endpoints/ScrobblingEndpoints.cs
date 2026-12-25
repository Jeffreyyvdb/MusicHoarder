using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scrobbling;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

public static class ScrobblingEndpoints
{
    private const string LastFmStatePurpose = "MusicHoarder.LastFm.OAuthState.v1";
    private static readonly TimeSpan LastFmStateTtl = TimeSpan.FromMinutes(15);
    public const int MinScrobbleDurationSeconds = 30;
    public const double MaxScrobbleThresholdSeconds = 240.0;

    public static IEndpointRouteBuilder MapScrobblingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/scrobbling")
            .WithTags("Scrobbling")
            .AddEndpointFilter<RequireNonDemoFilter>();

        group.MapGet("/status", GetStatus)
            .WithName("GetScrobblingStatus")
            .WithSummary("Returns the caller's Last.fm and ListenBrainz scrobbling status and outbox queue summary. Never returns raw secrets.");

        group.MapPatch("/preferences", UpdatePreferences)
            .WithName("UpdateScrobblingPreferences")
            .WithSummary("Updates per-user scrobbling preferences such as Now Playing updates.");

        group.MapGet("/lastfm/connect", LastFmConnect)
            .WithName("LastFmConnect")
            .WithSummary("Returns the Last.fm authorization URL to link the caller's Last.fm account.");

        group.MapGet("/lastfm/callback", LastFmCallback)
            .WithName("LastFmCallback")
            .WithSummary("Exchanges a Last.fm callback token for a session key and stores it encrypted for the caller.");

        group.MapPost("/lastfm/test", TestLastFm)
            .WithName("TestLastFmConnection")
            .WithSummary("Verifies the caller's saved Last.fm session against Last.fm.");

        group.MapDelete("/lastfm", DisconnectLastFm)
            .WithName("DisconnectLastFm")
            .WithSummary("Clears the caller's Last.fm credentials and cancels pending Last.fm outbox deliveries.");

        group.MapPut("/listenbrainz", SaveListenBrainz)
            .WithName("SaveListenBrainzSettings")
            .WithSummary("Saves the caller's encrypted ListenBrainz token and optional custom server URL.");

        group.MapPost("/listenbrainz/test", TestListenBrainz)
            .WithName("TestListenBrainzConnection")
            .WithSummary("Validates a ListenBrainz token (draft or saved) against the configured server.");

        group.MapDelete("/listenbrainz", DisconnectListenBrainz)
            .WithName("DisconnectListenBrainz")
            .WithSummary("Clears the caller's ListenBrainz credentials and cancels pending ListenBrainz outbox deliveries.");

        group.MapPost("/now-playing", ReportNowPlaying)
            .WithName("ReportScrobbleNowPlaying")
            .WithSummary("Queues a non-blocking Now Playing update for a track the caller has access to.");

        group.MapPost("/scrobble", SubmitScrobble)
            .WithName("SubmitScrobble")
            .WithSummary("Enqueues durable outbox scrobbles for a qualified track play after validating library scope.");

        group.MapPost("/queue/retry", RetryFailedQueue)
            .WithName("RetryFailedScrobbleQueue")
            .WithSummary("Requeues the caller's failed outbox scrobbles for currently connected providers.");

        group.MapDelete("/queue/failed", ClearFailedQueue)
            .WithName("ClearFailedScrobbleQueue")
            .WithSummary("Cancels the caller's failed outbox scrobbles.");

        return app;
    }

    internal static async Task<IResult> GetStatus(
        MusicHoarderDbContext db,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        var response = await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct);
        return Results.Ok(response);
    }

    internal static async Task<IResult> UpdatePreferences(
        UpdateScrobblingPreferencesRequest? body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        if (body is null)
            return Results.BadRequest(new { message = "Request body required." });

        var settings = await GetOrCreateSettingsAsync(db, currentUser.UserId, ct);
        settings.SendNowPlaying = body.SendNowPlaying;
        settings.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct));
    }

    internal static IResult LastFmConnect(
        HttpContext context,
        ICurrentUserAccessor currentUser,
        IDataProtectionProvider dataProtection,
        ILastFmScrobbleClient lastFm,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        IOptionsMonitor<FrontendOptions> frontendOptions)
    {
        if (!lastFmOptions.CurrentValue.IsConfigured)
            return Results.BadRequest(new { message = "Last.fm API key and secret are not configured by the instance administrator." });

        var protector = dataProtection.CreateProtector(LastFmStatePurpose).ToTimeLimitedDataProtector();
        var state = protector.Protect(currentUser.UserId.ToString("N"), LastFmStateTtl);

        var origin = ResolvePublicOrigin(context.Request, frontendOptions.CurrentValue);
        var callbackUrl = $"{origin}/api/scrobbling/lastfm/callback?state={Uri.EscapeDataString(state)}";
        var authorizationUrl = lastFm.BuildAuthorizeUrl(callbackUrl);

        return Results.Ok(new { authorizationUrl });
    }

    internal static async Task<IResult> LastFmCallback(
        string? token,
        string? state,
        HttpContext context,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IDataProtectionProvider dataProtection,
        ILastFmScrobbleClient lastFm,
        IOptionsMonitor<FrontendOptions> frontendOptions,
        CancellationToken ct)
    {
        var baseUrl = FrontendUrlResolver.NormalizePublicBaseUrl(frontendOptions.CurrentValue.PublicBaseUrl);
        var useBrowserRedirect = baseUrl.Length > 0;
        var jsonMode = string.Equals(
            context.Request.Headers["X-Scrobble-Callback-Mode"],
            "json",
            StringComparison.OrdinalIgnoreCase);

        IResult Fail(string code)
        {
            if (jsonMode)
                return Results.Ok(new { connected = false, username = (string?)null, error = code });
            if (useBrowserRedirect)
                return Results.Redirect($"{baseUrl}/settings?tab=account&lastfm_error={Uri.EscapeDataString(code)}");
            return Results.BadRequest(new { error = code });
        }

        if (string.IsNullOrWhiteSpace(token))
            return Fail("missing_token");

        if (string.IsNullOrWhiteSpace(state))
            return Fail("invalid_state");

        try
        {
            var protector = dataProtection.CreateProtector(LastFmStatePurpose).ToTimeLimitedDataProtector();
            var unprotectedUserId = protector.Unprotect(state);
            if (!string.Equals(unprotectedUserId, currentUser.UserId.ToString("N"), StringComparison.Ordinal))
                return Fail("invalid_state");
        }
        catch
        {
            return Fail("invalid_state");
        }

        var session = await lastFm.GetSessionAsync(token, ct);
        if (!session.Ok || string.IsNullOrWhiteSpace(session.SessionKey))
            return Fail("session_failed");

        var settings = await GetOrCreateSettingsAsync(db, currentUser.UserId, ct);
        settings.LastFmSessionKey = session.SessionKey;
        settings.LastFmUsername = session.Username;
        settings.LastFmConnectedAtUtc = DateTime.UtcNow;
        settings.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (jsonMode)
            return Results.Ok(new { connected = true, username = session.Username, error = (string?)null });
        if (useBrowserRedirect)
            return Results.Redirect($"{baseUrl}/settings?tab=account&lastfm_connected=1");

        return Results.Ok(new { connected = true, username = session.Username });
    }

    internal static async Task<IResult> TestLastFm(
        MusicHoarderDbContext db,
        ILastFmScrobbleClient lastFm,
        CancellationToken ct)
    {
        var settings = await db.UserScrobbleSettings.FirstOrDefaultAsync(ct);
        if (settings is null || !settings.IsLastFmConnected)
            return Results.BadRequest(new { ok = false, error = "Last.fm is not connected." });

        var result = await lastFm.TestConnectionAsync(settings.LastFmSessionKey!, ct);
        if (result.Ok && !string.IsNullOrWhiteSpace(result.Username)
            && !string.Equals(settings.LastFmUsername, result.Username, StringComparison.Ordinal))
        {
            settings.LastFmUsername = result.Username;
            settings.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new { ok = result.Ok, username = result.Username ?? settings.LastFmUsername, error = result.Error });
    }

    internal static async Task<IResult> DisconnectLastFm(
        MusicHoarderDbContext db,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        var settings = await db.UserScrobbleSettings.FirstOrDefaultAsync(ct);
        settings?.ClearLastFm();

        await CancelPendingProviderOutboxAsync(db, ScrobbleProvider.LastFm, "Last.fm disconnected.", ct);
        await db.SaveChangesAsync(ct);

        return Results.Ok(await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct));
    }

    internal static async Task<IResult> SaveListenBrainz(
        SaveListenBrainzRequest? body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IListenBrainzScrobbleClient listenBrainz,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        if (body is null)
            return Results.BadRequest(new { message = "Request body required." });

        var resolved = await ResolveListenBrainzAsync(
            body.BaseUrl,
            body.Token,
            fallbackToSavedBaseUrl: false,
            missingTokenError: "A ListenBrainz user token is required.",
            originChangedError: "Enter a user token when changing the ListenBrainz server URL.",
            db,
            currentUser,
            ct);
        if (resolved.Error is not null)
            return Results.BadRequest(new { message = resolved.Error });

        var validation = await listenBrainz.ValidateTokenAsync(resolved.BaseUrl, resolved.Token, ct);
        if (!validation.Ok)
            return Results.BadRequest(new { message = validation.Error ?? "Could not validate ListenBrainz token." });

        var settings = resolved.ExistingSettings ?? CreateSettings(db, currentUser.UserId);
        var persistedBaseUrl = string.Equals(resolved.BaseUrl, UserScrobbleSettings.DefaultListenBrainzBaseUrl, StringComparison.OrdinalIgnoreCase)
            ? null
            : resolved.BaseUrl;

        if (!resolved.UsingSavedToken)
        {
            settings.ListenBrainzToken = resolved.Token;
            settings.ListenBrainzConnectedAtUtc ??= DateTime.UtcNow;
            settings.ListenBrainzUsername = string.IsNullOrWhiteSpace(validation.Username) ? null : validation.Username;
        }
        else if (!string.IsNullOrWhiteSpace(validation.Username))
        {
            settings.ListenBrainzUsername = validation.Username;
        }

        settings.ListenBrainzBaseUrl = persistedBaseUrl;
        settings.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct));
    }

    private const string CustomServerRefused = "Only an admin can use a different ListenBrainz server.";
    private const string InvalidToken = "The ListenBrainz token contains invalid characters.";

    private readonly record struct ListenBrainzResolution(
        string BaseUrl,
        string Token,
        bool UsingSavedToken,
        UserScrobbleSettings? ExistingSettings,
        string? Error)
    {
        public static ListenBrainzResolution Fail(string error) =>
            new(string.Empty, string.Empty, false, null, error);
    }

    private static async Task<ListenBrainzResolution> ResolveListenBrainzAsync(
        string? rawBaseUrl,
        string? rawToken,
        bool fallbackToSavedBaseUrl,
        string missingTokenError,
        string originChangedError,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        if (HasControlCharacters(rawToken))
            return ListenBrainzResolution.Fail(InvalidToken);

        string? effectiveUrl = null;
        if (rawBaseUrl is not null || !fallbackToSavedBaseUrl)
        {
            if (!ListenBrainzScrobbleClient.TryNormalizeBaseUrl(rawBaseUrl, out effectiveUrl, out var urlError))
                return ListenBrainzResolution.Fail(urlError ?? "Invalid ListenBrainz server URL.");
        }

        UserScrobbleSettings? existing = null;
        var settingsLoaded = false;

        if (effectiveUrl is null)
        {
            existing = await db.UserScrobbleSettings.FirstOrDefaultAsync(ct);
            settingsLoaded = true;
            effectiveUrl = existing?.EffectiveListenBrainzBaseUrl ?? UserScrobbleSettings.DefaultListenBrainzBaseUrl;
        }

        if (!MayUseServer(currentUser, effectiveUrl))
            return ListenBrainzResolution.Fail(CustomServerRefused);

        if (!settingsLoaded)
            existing = await db.UserScrobbleSettings.FirstOrDefaultAsync(ct);

        var hasProvidedToken = !string.IsNullOrWhiteSpace(rawToken);
        if (hasProvidedToken)
            return new ListenBrainzResolution(effectiveUrl, rawToken!.Trim(), UsingSavedToken: false, existing, Error: null);

        if (existing is null || !existing.IsListenBrainzConnected)
            return ListenBrainzResolution.Fail(missingTokenError);

        var savedOrigin = ListenBrainzScrobbleClient.OriginOf(existing.EffectiveListenBrainzBaseUrl);
        var targetOrigin = ListenBrainzScrobbleClient.OriginOf(effectiveUrl);
        if (!string.Equals(savedOrigin, targetOrigin, StringComparison.OrdinalIgnoreCase))
            return ListenBrainzResolution.Fail(originChangedError);

        return new ListenBrainzResolution(effectiveUrl, existing.ListenBrainzToken!, UsingSavedToken: true, existing, Error: null);
    }

    /// <summary>
    /// The API itself calls this address, from inside the instance's network, and reports what came
    /// back. So only an admin chooses it: a member could otherwise probe internal services.
    /// </summary>
    private static bool MayUseServer(ICurrentUserAccessor currentUser, string normalizedUrl) =>
        currentUser.User?.IsAdmin == true
        || string.Equals(normalizedUrl, UserScrobbleSettings.DefaultListenBrainzBaseUrl, StringComparison.OrdinalIgnoreCase);

    private static bool HasControlCharacters(string? token) => token?.Trim().Any(char.IsControl) == true;

    internal static async Task<IResult> TestListenBrainz(
        TestListenBrainzRequest? body,
        MusicHoarderDbContext db,
        ICurrentUserAccessor currentUser,
        IListenBrainzScrobbleClient listenBrainz,
        CancellationToken ct)
    {
        var resolved = await ResolveListenBrainzAsync(
            body?.BaseUrl,
            body?.Token,
            fallbackToSavedBaseUrl: true,
            missingTokenError: "Enter a ListenBrainz user token to test.",
            originChangedError: "Enter a user token when testing a different server URL.",
            db,
            currentUser,
            ct);
        if (resolved.Error is not null)
            return Results.BadRequest(new { ok = false, error = resolved.Error });

        var result = await listenBrainz.ValidateTokenAsync(resolved.BaseUrl, resolved.Token, ct);
        if (result.Ok && resolved.UsingSavedToken && resolved.ExistingSettings is not null && !string.IsNullOrWhiteSpace(result.Username))
        {
            resolved.ExistingSettings.ListenBrainzUsername = result.Username;
            resolved.ExistingSettings.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new { ok = result.Ok, username = result.Username, error = result.Error });
    }

    internal static async Task<IResult> DisconnectListenBrainz(
        MusicHoarderDbContext db,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        var settings = await db.UserScrobbleSettings.FirstOrDefaultAsync(ct);
        settings?.ClearListenBrainz();

        await CancelPendingProviderOutboxAsync(db, ScrobbleProvider.ListenBrainz, "ListenBrainz disconnected.", ct);
        await db.SaveChangesAsync(ct);

        return Results.Ok(await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct));
    }

    internal static async Task<IResult> ReportNowPlaying(
        ScrobbleNowPlayingRequest? body,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser,
        ScrobbleWakeSignal signal,
        CancellationToken ct)
    {
        if (body is null || body.SongId <= 0)
            return Results.BadRequest(new { message = "A valid songId is required." });

        var found = await scopeResolver.ResolveSongForScrobbleAsync(db, body.SongId, ct);
        if (found is null)
            return Results.NotFound(new { error = "Song not found" });

        var settings = await db.UserScrobbleSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (settings is null || !settings.SendNowPlaying || !settings.HasAnyProvider)
            return Results.Ok(new { queued = false });

        var queued = signal.TryEnqueueNowPlaying(
            new NowPlayingWorkItem(currentUser.UserId, ScrobbleTrackPayload.From(found.Value.Song)));

        return Results.Accepted(value: new { queued });
    }

    internal static async Task<IResult> SubmitScrobble(
        SubmitScrobbleRequest? body,
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser,
        ScrobbleWakeSignal signal,
        CancellationToken ct)
    {
        if (body is null || body.SongId <= 0)
            return Results.BadRequest(new { message = "A valid songId is required." });

        var found = await scopeResolver.ResolveSongForScrobbleAsync(db, body.SongId, ct);
        if (found is null)
            return Results.NotFound(new { error = "Song not found" });

        var song = found.Value.Song;
        if (song.DurationSeconds is not > 0 || song.DurationSeconds.Value < MinScrobbleDurationSeconds)
            return Results.Ok(new { queued = 0, reason = "track_too_short" });

        if (body.ListenedSeconds is { } listened)
        {
            var requiredSeconds = Math.Min(song.DurationSeconds.Value * 0.5, MaxScrobbleThresholdSeconds);
            if (listened + 1.0 < requiredSeconds)
                return Results.Ok(new { queued = 0, reason = "below_threshold" });
        }

        var settings = await db.UserScrobbleSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (settings is null || !settings.HasAnyProvider)
            return Results.Ok(new { queued = 0, reason = "no_providers" });

        var now = DateTime.UtcNow;
        var playedAt = ClampPlayedAtUtc(body.PlayedAtUtc, now);
        var payload = ScrobbleTrackPayload.From(song);
        var callerId = currentUser.UserId;

        var items = new List<ScrobbleOutboxItem>(2);
        if (settings.IsLastFmConnected)
            items.Add(CreateOutboxItem(callerId, ScrobbleProvider.LastFm, payload, playedAt, now));
        if (settings.IsListenBrainzConnected)
            items.Add(CreateOutboxItem(callerId, ScrobbleProvider.ListenBrainz, payload, playedAt, now));

        if (items.Count == 0)
            return Results.Ok(new { queued = 0, reason = "no_providers" });

        db.ScrobbleOutboxItems.AddRange(items);
        await db.SaveChangesAsync(ct);
        signal.WakeOutbox();

        return Results.Accepted(value: new { queued = items.Count });
    }

    internal static async Task<IResult> RetryFailedQueue(
        MusicHoarderDbContext db,
        ScrobbleWakeSignal signal,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        var settings = await db.UserScrobbleSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var lastFmConnected = settings?.IsLastFmConnected == true;
        var listenBrainzConnected = settings?.IsListenBrainzConnected == true;

        if (lastFmConnected || listenBrainzConnected)
        {
            var failed = await db.ScrobbleOutboxItems
                .Where(i => i.Status == ScrobbleDeliveryStatus.Failed)
                .ToListAsync(ct);

            var now = DateTime.UtcNow;
            var requeued = 0;
            foreach (var item in failed)
            {
                var providerConnected = item.Provider switch
                {
                    ScrobbleProvider.LastFm => lastFmConnected,
                    ScrobbleProvider.ListenBrainz => listenBrainzConnected,
                    _ => false,
                };
                if (!providerConnected)
                    continue;

                item.Status = ScrobbleDeliveryStatus.Pending;
                item.AttemptCount = 0;
                item.LastError = null;
                item.NextAttemptAtUtc = now;
                requeued++;
            }

            if (requeued > 0)
            {
                await db.SaveChangesAsync(ct);
                signal.WakeOutbox();
            }
        }

        return Results.Ok(await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct));
    }

    internal static async Task<IResult> ClearFailedQueue(
        MusicHoarderDbContext db,
        IOptionsMonitor<LastFmOptions> lastFmOptions,
        CancellationToken ct)
    {
        var failed = await db.ScrobbleOutboxItems
            .Where(i => i.Status == ScrobbleDeliveryStatus.Failed)
            .ToListAsync(ct);

        if (failed.Count > 0)
        {
            foreach (var item in failed)
                item.Status = ScrobbleDeliveryStatus.Cancelled;

            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(await BuildStatusAsync(db, lastFmOptions.CurrentValue, ct));
    }

    private static ScrobbleOutboxItem CreateOutboxItem(
        Guid userId, ScrobbleProvider provider, ScrobbleTrackPayload payload, DateTime playedAtUtc, DateTime nowUtc) => new()
        {
            UserId = userId,
            Provider = provider,
            SongId = payload.SongId,
            Title = payload.Title,
            Artist = payload.Artist,
            Album = payload.Album,
            AlbumArtist = payload.AlbumArtist,
            TrackNumber = payload.TrackNumber,
            DurationSeconds = payload.DurationSeconds,
            MusicBrainzRecordingId = payload.MusicBrainzRecordingId,
            MusicBrainzReleaseId = payload.MusicBrainzReleaseId,
            PlayedAtUtc = playedAtUtc,
            Status = ScrobbleDeliveryStatus.Pending,
            AttemptCount = 0,
            NextAttemptAtUtc = nowUtc,
            CreatedAtUtc = nowUtc,
        };

    private static DateTime ClampPlayedAtUtc(DateTime? requested, DateTime nowUtc)
    {
        if (requested is null)
            return nowUtc;
        var utc = requested.Value.Kind == DateTimeKind.Utc
            ? requested.Value
            : requested.Value.ToUniversalTime();
        var min = nowUtc.AddDays(-14);
        var max = nowUtc.AddMinutes(5);
        if (utc < min) return min;
        if (utc > max) return max;
        return utc;
    }

    private static async Task CancelPendingProviderOutboxAsync(
        MusicHoarderDbContext db, ScrobbleProvider provider, string reason, CancellationToken ct)
    {
        var active = await db.ScrobbleOutboxItems
            .Where(i => i.Provider == provider
                && (i.Status == ScrobbleDeliveryStatus.Pending || i.Status == ScrobbleDeliveryStatus.Failed))
            .ToListAsync(ct);

        foreach (var item in active)
        {
            item.Status = ScrobbleDeliveryStatus.Cancelled;
            item.SetError(reason);
        }
    }

    private static async Task<UserScrobbleSettings> GetOrCreateSettingsAsync(
        MusicHoarderDbContext db, Guid ownerUserId, CancellationToken ct)
    {
        var existing = await db.UserScrobbleSettings.FirstOrDefaultAsync(ct);
        return existing ?? CreateSettings(db, ownerUserId);
    }

    private static UserScrobbleSettings CreateSettings(MusicHoarderDbContext db, Guid ownerUserId)
    {
        var created = new UserScrobbleSettings
        {
            OwnerUserId = ownerUserId,
            SendNowPlaying = true,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        db.UserScrobbleSettings.Add(created);
        return created;
    }

    private static async Task<ScrobblingStatusResponse> BuildStatusAsync(
        MusicHoarderDbContext db, LastFmOptions lastFmOptions, CancellationToken ct)
    {
        var settings = await db.UserScrobbleSettings.AsNoTracking().FirstOrDefaultAsync(ct);

        var pendingCount = await db.ScrobbleOutboxItems.AsNoTracking()
            .CountAsync(i => i.Status == ScrobbleDeliveryStatus.Pending, ct);
        var failedCount = await db.ScrobbleOutboxItems.AsNoTracking()
            .CountAsync(i => i.Status == ScrobbleDeliveryStatus.Failed, ct);
        var lastScrobbledAtUtc = await db.ScrobbleOutboxItems.AsNoTracking()
            .Where(i => i.Status == ScrobbleDeliveryStatus.Delivered)
            .MaxAsync(i => i.DeliveredAtUtc, ct);
        var lastError = await db.ScrobbleOutboxItems.AsNoTracking()
            .Where(i => (i.Status == ScrobbleDeliveryStatus.Pending || i.Status == ScrobbleDeliveryStatus.Failed)
                && i.LastError != null)
            .OrderByDescending(i => i.Id)
            .Select(i => i.LastError)
            .FirstOrDefaultAsync(ct);

        return new ScrobblingStatusResponse(
            LastFmAppConfigured: lastFmOptions.IsConfigured,
            LastFmConnected: settings?.IsLastFmConnected == true,
            LastFmUsername: settings?.IsLastFmConnected == true ? settings.LastFmUsername : null,
            ListenBrainzConnected: settings?.IsListenBrainzConnected == true,
            ListenBrainzBaseUrl: settings?.EffectiveListenBrainzBaseUrl ?? UserScrobbleSettings.DefaultListenBrainzBaseUrl,
            ListenBrainzUsername: settings?.IsListenBrainzConnected == true ? settings.ListenBrainzUsername : null,
            SendNowPlaying: settings?.SendNowPlaying ?? true,
            Queue: new ScrobbleQueueSummary(pendingCount, failedCount, lastScrobbledAtUtc, lastError));
    }

    private static string ResolvePublicOrigin(HttpRequest request, FrontendOptions frontend)
    {
        var configured = FrontendUrlResolver.NormalizePublicBaseUrl(frontend.PublicBaseUrl);
        if (configured.Length > 0)
            return configured;
        return $"{request.Scheme}://{request.Host}";
    }
}

public sealed record ScrobblingStatusResponse(
    bool LastFmAppConfigured,
    bool LastFmConnected,
    string? LastFmUsername,
    bool ListenBrainzConnected,
    string ListenBrainzBaseUrl,
    string? ListenBrainzUsername,
    bool SendNowPlaying,
    ScrobbleQueueSummary Queue);

public sealed record ScrobbleQueueSummary(
    int PendingCount,
    int FailedCount,
    DateTime? LastScrobbledAtUtc,
    string? LastError);

public sealed record UpdateScrobblingPreferencesRequest(bool SendNowPlaying);

public sealed record SaveListenBrainzRequest(string? BaseUrl, string? Token);

public sealed record TestListenBrainzRequest(string? BaseUrl, string? Token);

public sealed record ScrobbleNowPlayingRequest(int SongId);

public sealed record SubmitScrobbleRequest(int SongId, DateTime? PlayedAtUtc = null, double? ListenedSeconds = null);
