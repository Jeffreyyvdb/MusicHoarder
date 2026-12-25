using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scrobbling;
using MusicHoarder.Api.Settings.Instance;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Tests.Scrobbling;

public class ScrobblingTests
{
    private static MusicHoarderDbContext CreateDb(
        string dbName,
        CurrentUser? user = null,
        ISecretColumnProtector? protector = null)
    {
        var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var accessor = new FixedCurrentUserAccessor(user);
        return protector is null
            ? new MusicHoarderDbContext(opts, accessor)
            : new MusicHoarderDbContext(opts, accessor, protector);
    }

    private static CurrentUser MakeUser(Guid? id = null, UserRole role = UserRole.Admin, Capability caps = Capability.TrackListening) =>
        new(id ?? Guid.NewGuid(), "listener@example.com", role, "Listener", caps);

    [Fact]
    public void LastFm_ComputeSignature_SortsParametersAndExcludesFormat()
    {
        var sig = LastFmScrobbleClient.ComputeSignature(new Dictionary<string, string>
        {
            ["token"] = "tok123",
            ["method"] = "auth.getSession",
            ["api_key"] = "key123",
            ["format"] = "json",
            ["callback"] = "ignored",
        }, "secret456");

        // Sorted: api_keykey123methodauth.getSessiontokentok123secret456
        Assert.Equal(32, sig.Length);
        Assert.Equal(sig, sig.ToLowerInvariant());

        // Same params without format/callback produce identical signature.
        var sigWithoutExcluded = LastFmScrobbleClient.ComputeSignature(new Dictionary<string, string>
        {
            ["api_key"] = "key123",
            ["method"] = "auth.getSession",
            ["token"] = "tok123",
        }, "secret456");
        Assert.Equal(sigWithoutExcluded, sig);
    }

    [Fact]
    public async Task LastFmClient_ClassifiesTransientAndPermanentErrors()
    {
        var opts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions
        {
            ApiKey = "k",
            ApiSecret = "s",
            ApiBaseUrl = "https://ws.audioscrobbler.com/2.0/",
        });
        var track = new ScrobbleTrackPayload(1, "Track", "Artist", "Album", null, 1, 200, null, null);

        // HTTP 429 with Retry-After -> Transient
        var rateLimited = new LastFmScrobbleClient(new HttpClient(new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return resp;
        })), opts);
        var r429 = await rateLimited.ScrobbleBatchAsync("sk", [new ScrobbleSubmission(track, DateTime.UtcNow)], CancellationToken.None);
        Assert.Equal(ScrobbleDeliveryOutcomeKind.TransientFailure, r429.Kind);
        Assert.Equal(TimeSpan.FromSeconds(90), r429.RetryAfter);

        // Last.fm error 16 (Temporarily unavailable) -> Transient
        var tempUnavailable = new LastFmScrobbleClient(new HttpClient(new StubHandler(_ =>
            JsonResponse(HttpStatusCode.OK, """{"error":16,"message":"Temporarily unavailable"}"""))), opts);
        var r16 = await tempUnavailable.ScrobbleBatchAsync("sk", [new ScrobbleSubmission(track, DateTime.UtcNow)], CancellationToken.None);
        Assert.Equal(ScrobbleDeliveryOutcomeKind.TransientFailure, r16.Kind);

        // Last.fm error 9 (Invalid session key) -> Permanent
        var badSession = new LastFmScrobbleClient(new HttpClient(new StubHandler(_ =>
            JsonResponse(HttpStatusCode.OK, """{"error":9,"message":"Invalid session key"}"""))), opts);
        var r9 = await badSession.ScrobbleBatchAsync("sk", [new ScrobbleSubmission(track, DateTime.UtcNow)], CancellationToken.None);
        Assert.Equal(ScrobbleDeliveryOutcomeKind.PermanentFailure, r9.Kind);
    }

    [Fact]
    public async Task ListenBrainzClient_ValidatesCustomUrlAndSubmitsListens()
    {
        Assert.True(ListenBrainzScrobbleClient.TryNormalizeBaseUrl(null, out var defUrl, out _));
        Assert.Equal(UserScrobbleSettings.DefaultListenBrainzBaseUrl, defUrl);

        Assert.True(ListenBrainzScrobbleClient.TryNormalizeBaseUrl("https://lb.selfhosted.local/", out var customUrl, out _));
        Assert.Equal("https://lb.selfhosted.local", customUrl);

        Assert.False(ListenBrainzScrobbleClient.TryNormalizeBaseUrl("ftp://bad.example", out _, out _));
        Assert.False(ListenBrainzScrobbleClient.TryNormalizeBaseUrl("https://user:pass@bad.example", out _, out _));

        string? capturedAuth = null;
        string? capturedBody = null;
        Uri? capturedUri = null;
        var client = new ListenBrainzScrobbleClient(new HttpClient(new StubHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            return JsonResponse(HttpStatusCode.OK, """{"status":"ok"}""");
        })));

        var track = new ScrobbleTrackPayload(7, "Nights", "Frank Ocean", "Blonde", null, 9, 307, "mbid-rec", "mbid-rel");
        var outcome = await client.ScrobbleBatchAsync("https://lb.selfhosted.local", "my-token", [new ScrobbleSubmission(track, new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc))], CancellationToken.None);

        Assert.Equal(ScrobbleDeliveryOutcomeKind.Delivered, outcome.Kind);
        Assert.Equal("https://lb.selfhosted.local/1/submit-listens", capturedUri?.ToString());
        Assert.Equal("Token my-token", capturedAuth);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"listen_type\":\"single\"", capturedBody);
        Assert.Contains("\"artist_name\":\"Frank Ocean\"", capturedBody);
        Assert.Contains("\"recording_mbid\":\"mbid-rec\"", capturedBody);
    }

    [Fact]
    public async Task Credentials_AreEncryptedWithSecretProtector_AndNeverReturnedByStatus()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var protector = new PrefixSecretProtector();
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions { ApiKey = "ak", ApiSecret = "as" });

        await using (var db = CreateDb(dbName, user, protector))
        {
            var result = await ScrobblingEndpoints.SaveListenBrainz(
                new SaveListenBrainzRequest("https://lb.example.org", "super-secret-lb-token"),
                db,
                new FixedCurrentUserAccessor(user),
                new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok()),
                lastFmOpts,
                CancellationToken.None);

            var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(result);
            Assert.True(ok.Value!.ListenBrainzConnected);
            Assert.Equal("https://lb.example.org", ok.Value.ListenBrainzBaseUrl);
            Assert.Equal("alex_lb", ok.Value.ListenBrainzUsername);

            // Serialize response and ensure raw token never appears anywhere.
            var serialized = JsonSerializer.Serialize(ok.Value);
            Assert.DoesNotContain("super-secret-lb-token", serialized);
            Assert.True(protector.ProtectCalls > 0);
        }

        // Different user cannot see first user's scrobble settings.
        var otherUser = MakeUser();
        await using (var otherDb = CreateDb(dbName, otherUser, protector))
        {
            var statusResult = await ScrobblingEndpoints.GetStatus(otherDb, lastFmOpts, CancellationToken.None);
            var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(statusResult);
            Assert.False(ok.Value!.ListenBrainzConnected);
            Assert.False(ok.Value.LastFmConnected);
        }
    }

    [Fact]
    public async Task SubmitScrobble_EnforcesLibraryScope_30sMinimum_AndThreshold()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var signal = new ScrobbleWakeSignal();

        await using var db = CreateDb(dbName, user);
        db.UserScrobbleSettings.Add(new UserScrobbleSettings
        {
            OwnerUserId = user.Id,
            LastFmSessionKey = "sk-1",
            LastFmUsername = "alex_fm",
            ListenBrainzToken = "lb-1",
        });
        await db.SaveChangesAsync();

        // 1. Unauthorized song -> 404
        var deniedScope = new StubLibraryScopeResolver(null);
        var notFound = await ScrobblingEndpoints.SubmitScrobble(
            new SubmitScrobbleRequest(999, DateTime.UtcNow, 150),
            db, deniedScope, new FixedCurrentUserAccessor(user), signal, CancellationToken.None);
        Assert.Equal(404, (notFound as IStatusCodeHttpResult)?.StatusCode);

        // 2. Track shorter than 30 seconds -> queued: 0
        var shortSong = new SongScrobbleRef(10, "Interlude", "Artist", "Album", null, 1, 25, null, null);
        var shortScope = new StubLibraryScopeResolver((shortSong, new LibrarySlice(user.Id, true, null)));
        await ScrobblingEndpoints.SubmitScrobble(
            new SubmitScrobbleRequest(10, DateTime.UtcNow, 25),
            db, shortScope, new FixedCurrentUserAccessor(user), signal, CancellationToken.None);
        Assert.Empty(db.ScrobbleOutboxItems.ToList());

        // 3. Track skipped at 10 seconds -> queued: 0
        var fullSong = new SongScrobbleRef(11, "Real Track", "Artist", "Album", null, 2, 200, null, null);
        var fullScope = new StubLibraryScopeResolver((fullSong, new LibrarySlice(user.Id, true, null)));
        await ScrobblingEndpoints.SubmitScrobble(
            new SubmitScrobbleRequest(11, DateTime.UtcNow, 10),
            db, fullScope, new FixedCurrentUserAccessor(user), signal, CancellationToken.None);
        Assert.Empty(db.ScrobbleOutboxItems.ToList());

        // 4. Qualified play (>= 50% of 200s) -> inserts 2 durable outbox rows (Last.fm + ListenBrainz)
        var accepted = await ScrobblingEndpoints.SubmitScrobble(
            new SubmitScrobbleRequest(11, DateTime.UtcNow, 105),
            db, fullScope, new FixedCurrentUserAccessor(user), signal, CancellationToken.None);
        Assert.Equal(202, (accepted as IStatusCodeHttpResult)?.StatusCode);

        var queued = await db.ScrobbleOutboxItems.ToListAsync();
        Assert.Equal(2, queued.Count);
        Assert.Contains(queued, q => q.Provider == ScrobbleProvider.LastFm && q.Status == ScrobbleDeliveryStatus.Pending);
        Assert.Contains(queued, q => q.Provider == ScrobbleProvider.ListenBrainz && q.Status == ScrobbleDeliveryStatus.Pending);
    }

    [Fact]
    public async Task OutboxProcessor_RetriesTransientFailuresWithBackoff_AndSurvivesRestart()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var db = CreateDb(dbName, user))
        {
            db.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = user.Id,
                ListenBrainzToken = "lb-tok",
            });
            db.ScrobbleOutboxItems.Add(new ScrobbleOutboxItem
            {
                UserId = user.Id,
                Provider = ScrobbleProvider.ListenBrainz,
                SongId = 42,
                Title = "Track",
                Artist = "Artist",
                PlayedAtUtc = t0,
                Status = ScrobbleDeliveryStatus.Pending,
                NextAttemptAtUtc = t0,
                CreatedAtUtc = t0,
            });
            await db.SaveChangesAsync();
        }

        // Attempt 1: transient 503 failure -> backoff 30s
        var failingLb = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Transient("HTTP 503"));
        await using (var db = CreateDb(dbName, user))
        {
            var processor = new ScrobbleOutboxProcessor(db, new StubLastFmClient(ScrobbleDeliveryOutcome.Ok()), failingLb, NullLogger<ScrobbleOutboxProcessor>.Instance);
            var processed = await processor.ProcessDueBatchAsync(t0);
            Assert.Equal(1, processed);

            var item = await db.ScrobbleOutboxItems.SingleAsync();
            Assert.Equal(ScrobbleDeliveryStatus.Pending, item.Status);
            Assert.Equal(1, item.AttemptCount);
            Assert.Equal(t0.AddSeconds(30), item.NextAttemptAtUtc);
            Assert.Contains("503", item.LastError);
        }

        // Before backoff elapses, nothing is processed (simulating a fresh DbContext / server restart).
        var succeedingLb = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());
        await using (var db = CreateDb(dbName, user))
        {
            var processor = new ScrobbleOutboxProcessor(db, new StubLastFmClient(ScrobbleDeliveryOutcome.Ok()), succeedingLb, NullLogger<ScrobbleOutboxProcessor>.Instance);
            Assert.Equal(0, await processor.ProcessDueBatchAsync(t0.AddSeconds(15)));

            // Once backoff elapses, item is delivered.
            Assert.Equal(1, await processor.ProcessDueBatchAsync(t0.AddSeconds(31)));
            var item = await db.ScrobbleOutboxItems.SingleAsync();
            Assert.Equal(ScrobbleDeliveryStatus.Delivered, item.Status);
            Assert.Equal(2, item.AttemptCount);
            Assert.NotNull(item.DeliveredAtUtc);
            Assert.Null(item.LastError);
        }
    }

    [Fact]
    public async Task OutboxProcessor_OneAccountsBrokenDelivery_DoesNotHoldUpOrRepeatTheOthers()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var users = new[] { MakeUser(Guid.NewGuid()), MakeUser(Guid.NewGuid()), MakeUser(Guid.NewGuid()) };
        string[] tokens = ["first", "broken", "last"];

        await using var db = CreateDb(dbName, users[0]);
        for (var i = 0; i < users.Length; i++)
        {
            db.UserScrobbleSettings.Add(new UserScrobbleSettings { OwnerUserId = users[i].Id, ListenBrainzToken = tokens[i] });
            db.ScrobbleOutboxItems.Add(new ScrobbleOutboxItem
            {
                UserId = users[i].Id,
                Provider = ScrobbleProvider.ListenBrainz,
                SongId = 1,
                Title = "Track",
                Artist = "Artist",
                PlayedAtUtc = t0.AddSeconds(i),
                Status = ScrobbleDeliveryStatus.Pending,
                NextAttemptAtUtc = t0,
                CreatedAtUtc = t0,
            });
        }
        await db.SaveChangesAsync();

        var client = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok(), throwsForToken: "broken");
        var processor = new ScrobbleOutboxProcessor(db, new StubLastFmClient(ScrobbleDeliveryOutcome.Ok()), client, NullLogger<ScrobbleOutboxProcessor>.Instance);
        await processor.ProcessDueBatchAsync(t0.AddSeconds(10));
        await processor.ProcessDueBatchAsync(t0.AddSeconds(11));

        Assert.Equal(3, client.SentTokens.Count);
        Assert.Equal(new HashSet<string>(["first", "broken", "last"]), client.SentTokens.ToHashSet());
        var items = await db.ScrobbleOutboxItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.PlayedAtUtc).ToListAsync();
        Assert.Equal(
            [ScrobbleDeliveryStatus.Delivered, ScrobbleDeliveryStatus.Pending, ScrobbleDeliveryStatus.Delivered],
            items.Select(i => i.Status));
        Assert.Equal(1, items[1].AttemptCount);
    }

    [Theory]
    [InlineData(UserRole.Member, "http://10.0.0.5:8080", "token", false)]
    [InlineData(UserRole.Member, null, "token", true)]
    [InlineData(UserRole.Admin, "http://10.0.0.5:8080", "token", true)]
    [InlineData(UserRole.Admin, null, "to\nken", false)]
    public async Task ListenBrainz_OnlyAnAdminPicksTheServer_AndBrokenTokensAreRefused(
        UserRole role, string? baseUrl, string token, bool accepted)
    {
        var user = new FixedCurrentUserAccessor(MakeUser(role: role));
        await using var db = CreateDb(Guid.NewGuid().ToString("N"), user.User!);
        var lastFm = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        var lbClient = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());
        var tested = await ScrobblingEndpoints.TestListenBrainz(
            new TestListenBrainzRequest(baseUrl, token), db, user, lbClient, default);
        var saved = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest(baseUrl, token), db, user, lbClient, lastFm, default);

        var expected = accepted ? 200 : 400;
        Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(tested).StatusCode);
        Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(saved).StatusCode);
        Assert.Equal(accepted, await db.UserScrobbleSettings.AnyAsync());
    }

    [Fact]
    public async Task DisconnectingProvider_ClearsCredentialsAndCancelsOnlyThatProvidersPendingRows()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var now = DateTime.UtcNow;
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions { ApiKey = "k", ApiSecret = "s" });

        await using var db = CreateDb(dbName, user);
        db.UserScrobbleSettings.Add(new UserScrobbleSettings
        {
            OwnerUserId = user.Id,
            LastFmSessionKey = "sk-1",
            LastFmUsername = "alex_fm",
            ListenBrainzToken = "lb-1",
        });
        db.ScrobbleOutboxItems.AddRange(
            new ScrobbleOutboxItem
            {
                UserId = user.Id, Provider = ScrobbleProvider.LastFm, SongId = 1,
                Title = "A", Artist = "B", PlayedAtUtc = now, Status = ScrobbleDeliveryStatus.Pending,
                NextAttemptAtUtc = now, CreatedAtUtc = now,
            },
            new ScrobbleOutboxItem
            {
                UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1,
                Title = "A", Artist = "B", PlayedAtUtc = now, Status = ScrobbleDeliveryStatus.Pending,
                NextAttemptAtUtc = now, CreatedAtUtc = now,
            });
        await db.SaveChangesAsync();

        await ScrobblingEndpoints.DisconnectLastFm(db, lastFmOpts, CancellationToken.None);

        var settings = await db.UserScrobbleSettings.SingleAsync();
        Assert.False(settings.IsLastFmConnected);
        Assert.Null(settings.LastFmSessionKey);
        Assert.Null(settings.LastFmUsername);
        Assert.True(settings.IsListenBrainzConnected);

        var items = await db.ScrobbleOutboxItems.OrderBy(i => i.Provider).ToListAsync();
        Assert.Equal(ScrobbleDeliveryStatus.Cancelled, items[0].Status);
        Assert.Equal(ScrobbleDeliveryStatus.Pending, items[1].Status);
    }

    [Fact]
    public async Task LastFmCallback_ExchangesTokenAndSavesEncryptedSession()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var dp = DataProtectionProvider.Create("MusicHoarder-Test");
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions
        {
            ApiKey = "k",
            ApiSecret = "s",
            AuthBaseUrl = "https://www.last.fm/api/auth/",
        });
        var frontendOpts = new StaticOptionsMonitor<FrontendOptions>(new FrontendOptions
        {
            PublicBaseUrl = "https://music.example.com",
        });

        var lastFm = new StubLastFmClient(
            ScrobbleDeliveryOutcome.Ok(),
            new LastFmSessionResult(true, "session-key-xyz", "alex_fm", null));

        var httpConnect = new DefaultHttpContext();
        var connectResult = ScrobblingEndpoints.LastFmConnect(
            httpConnect, new FixedCurrentUserAccessor(user), dp, lastFm, lastFmOpts, frontendOpts);
        Assert.Equal(200, (connectResult as IStatusCodeHttpResult)?.StatusCode);
        Assert.NotNull(lastFm.LastCallbackUrl);

        var cbUri = new Uri(lastFm.LastCallbackUrl!);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(cbUri.Query)["state"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(state));

        await using var db = CreateDb(dbName, user, new PrefixSecretProtector());
        var httpCb = new DefaultHttpContext();
        httpCb.Request.Headers["X-Scrobble-Callback-Mode"] = "json";

        var cbResult = await ScrobblingEndpoints.LastFmCallback(
            "auth-token-123", state, httpCb, db, new FixedCurrentUserAccessor(user), dp, lastFm, frontendOpts, CancellationToken.None);
        Assert.Equal(200, (cbResult as IStatusCodeHttpResult)?.StatusCode);

        var saved = await db.UserScrobbleSettings.SingleAsync();
        Assert.True(saved.IsLastFmConnected);
        Assert.Equal("alex_fm", saved.LastFmUsername);
        Assert.Equal("session-key-xyz", saved.LastFmSessionKey);
    }

    [Fact]
    public async Task MemberWriteGuard_AllowsMemberScrobbling_AndDemoReadOnlyBlocksDemo()
    {
        var member = MakeUser(role: UserRole.Member, caps: Capability.TrackListening);
        var reached = false;
        var memberMiddleware = new MemberWriteGuardMiddleware(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        });

        foreach (var (method, path) in new[]
        {
            ("PUT", "/api/scrobbling/listenbrainz"),
            ("PATCH", "/api/scrobbling/preferences"),
            ("POST", "/api/scrobbling/now-playing"),
            ("POST", "/api/scrobbling/scrobble"),
            ("POST", "/api/scrobbling/queue/retry"),
            ("DELETE", "/api/scrobbling/queue/failed"),
            ("DELETE", "/api/scrobbling/lastfm"),
        })
        {
            reached = false;
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            await memberMiddleware.InvokeAsync(ctx, new FixedCurrentUserAccessor(member));
            Assert.True(reached, $"Expected member to be allowed {method} {path}");
        }

        // Demo user is blocked by DemoReadOnlyMiddleware
        var demo = MakeUser(role: UserRole.Demo, caps: Capability.None);
        var demoReached = false;
        var demoMiddleware = new DemoReadOnlyMiddleware(_ =>
        {
            demoReached = true;
            return Task.CompletedTask;
        });
        var demoCtx = new DefaultHttpContext();
        demoCtx.Request.Method = "POST";
        demoCtx.Request.Path = "/api/scrobbling/scrobble";
        await demoMiddleware.InvokeAsync(demoCtx, new FixedCurrentUserAccessor(demo));
        Assert.False(demoReached);
        Assert.Equal(403, demoCtx.Response.StatusCode);
    }

    [Fact]
    public async Task LastFmClient_ScrobbleBatch_EncodesIndexedFormFieldsAndEnforcesMaxBatchSize()
    {
        var opts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions
        {
            ApiKey = "key123",
            ApiSecret = "secret456",
            ApiBaseUrl = "https://ws.audioscrobbler.com/2.0/",
        });

        var postCount = 0;
        string? capturedForm = null;
        var client = new LastFmScrobbleClient(new HttpClient(new StubHandler(async req =>
        {
            postCount++;
            capturedForm = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            return JsonResponse(HttpStatusCode.OK, """{"scrobbles":{"@attr":{"accepted":2,"ignored":0}}}""");
        })), opts);

        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddMinutes(4);
        var track0 = new ScrobbleTrackPayload(1, "Nights", "Frank Ocean", "Blonde", "Frank Ocean", 9, 307, "mbid-0", null);
        var track1 = new ScrobbleTrackPayload(2, "Solo", "Frank Ocean", null, null, null, null, null, null);

        var outcome = await client.ScrobbleBatchAsync(
            "sk-batch",
            [new ScrobbleSubmission(track0, t0), new ScrobbleSubmission(track1, t1)],
            CancellationToken.None);

        Assert.Equal(ScrobbleDeliveryOutcomeKind.Delivered, outcome.Kind);
        Assert.Equal(1, postCount);
        Assert.NotNull(capturedForm);

        var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(capturedForm!)
            .ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);

        Assert.Equal("track.scrobble", form["method"]);
        Assert.Equal("key123", form["api_key"]);
        Assert.Equal("sk-batch", form["sk"]);
        Assert.Equal("json", form["format"]);
        Assert.Equal("Frank Ocean", form["artist[0]"]);
        Assert.Equal("Nights", form["track[0]"]);
        Assert.Equal(new DateTimeOffset(t0).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), form["timestamp[0]"]);
        Assert.Equal("Blonde", form["album[0]"]);
        Assert.Equal("Frank Ocean", form["albumArtist[0]"]);
        Assert.Equal("9", form["trackNumber[0]"]);
        Assert.Equal("307", form["duration[0]"]);
        Assert.Equal("mbid-0", form["mbid[0]"]);
        Assert.Equal("Frank Ocean", form["artist[1]"]);
        Assert.Equal("Solo", form["track[1]"]);
        Assert.Equal(new DateTimeOffset(t1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), form["timestamp[1]"]);
        Assert.False(form.ContainsKey("album[1]"));

        var signedParams = form
            .Where(kv => kv.Key != "api_sig" && kv.Key != "format")
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        Assert.Equal(LastFmScrobbleClient.ComputeSignature(signedParams, "secret456"), form["api_sig"]);

        var tooMany = Enumerable.Range(0, LastFmScrobbleClient.MaxBatchSize + 1)
            .Select(i => new ScrobbleSubmission(track1, t0.AddSeconds(i)))
            .ToList();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.ScrobbleBatchAsync("sk-batch", tooMany, CancellationToken.None));
    }

    [Fact]
    public async Task ListenBrainzClient_ScrobbleBatch_UsesImportListenTypeInChronologicalOrder()
    {
        var bodies = new List<string>();
        var client = new ListenBrainzScrobbleClient(new HttpClient(new StubHandler(async req =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync());
            return JsonResponse(HttpStatusCode.OK, """{"status":"ok"}""");
        })));

        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var submissions = new[]
        {
            new ScrobbleSubmission(new ScrobbleTrackPayload(1, "First", "Artist A", "Album", null, 1, 180, null, null), t0),
            new ScrobbleSubmission(new ScrobbleTrackPayload(2, "Second", "Artist B", null, null, 2, 210, null, null), t0.AddMinutes(3)),
            new ScrobbleSubmission(new ScrobbleTrackPayload(3, "Third", "Artist C", null, null, 3, 240, null, null), t0.AddMinutes(7)),
        };

        var batchOutcome = await client.ScrobbleBatchAsync("https://lb.selfhosted.local", "tok", submissions, CancellationToken.None);
        Assert.Equal(ScrobbleDeliveryOutcomeKind.Delivered, batchOutcome.Kind);
        Assert.Single(bodies);

        using var batchDoc = JsonDocument.Parse(bodies[0]);
        Assert.Equal("import", batchDoc.RootElement.GetProperty("listen_type").GetString());
        var payload = batchDoc.RootElement.GetProperty("payload");
        Assert.Equal(3, payload.GetArrayLength());
        Assert.Equal("First", payload[0].GetProperty("track_metadata").GetProperty("track_name").GetString());
        Assert.Equal(new DateTimeOffset(t0).ToUnixTimeSeconds(), payload[0].GetProperty("listened_at").GetInt64());
        Assert.Equal("Second", payload[1].GetProperty("track_metadata").GetProperty("track_name").GetString());
        Assert.Equal("Third", payload[2].GetProperty("track_metadata").GetProperty("track_name").GetString());
        Assert.Equal(new DateTimeOffset(t0.AddMinutes(7)).ToUnixTimeSeconds(), payload[2].GetProperty("listened_at").GetInt64());

        var singleOutcome = await client.ScrobbleBatchAsync("https://lb.selfhosted.local", "tok", [submissions[0]], CancellationToken.None);
        Assert.Equal(ScrobbleDeliveryOutcomeKind.Delivered, singleOutcome.Kind);
        using var singleDoc = JsonDocument.Parse(bodies[1]);
        Assert.Equal("single", singleDoc.RootElement.GetProperty("listen_type").GetString());
    }

    [Fact]
    public async Task OutboxProcessor_BatchesSingleUserBacklogIntoSinglePostPerProviderAndSingleSaveChanges()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var seedDb = CreateDb(dbName, user))
        {
            seedDb.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = user.Id,
                LastFmSessionKey = "sk-1",
                ListenBrainzToken = "lb-1",
            });
            for (var i = 0; i < 50; i++)
            {
                var playedAt = t0.AddSeconds(i);
                seedDb.ScrobbleOutboxItems.Add(new ScrobbleOutboxItem
                {
                    UserId = user.Id,
                    Provider = ScrobbleProvider.LastFm,
                    SongId = i + 1,
                    Title = $"Track {i}",
                    Artist = "Artist",
                    PlayedAtUtc = playedAt,
                    Status = ScrobbleDeliveryStatus.Pending,
                    NextAttemptAtUtc = t0,
                    CreatedAtUtc = t0,
                });
                seedDb.ScrobbleOutboxItems.Add(new ScrobbleOutboxItem
                {
                    UserId = user.Id,
                    Provider = ScrobbleProvider.ListenBrainz,
                    SongId = i + 1,
                    Title = $"Track {i}",
                    Artist = "Artist",
                    PlayedAtUtc = playedAt,
                    Status = ScrobbleDeliveryStatus.Pending,
                    NextAttemptAtUtc = t0,
                    CreatedAtUtc = t0,
                });
            }
            await seedDb.SaveChangesAsync();
        }

        var lastFm = new StubLastFmClient(ScrobbleDeliveryOutcome.Ok());
        var listenBrainz = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());
        var saveChangesCalls = 0;

        await using (var db = CreateDb(dbName, user))
        {
            db.SavingChanges += (_, _) => saveChangesCalls++;
            var processor = new ScrobbleOutboxProcessor(db, lastFm, listenBrainz, NullLogger<ScrobbleOutboxProcessor>.Instance);
            var processed = await processor.ProcessDueBatchAsync(t0.AddMinutes(1), batchSize: 100);
            Assert.Equal(100, processed);
        }

        Assert.Equal(1, saveChangesCalls);
        Assert.Single(lastFm.ScrobbleBatches);
        Assert.Single(listenBrainz.ScrobbleBatches);

        var lastFmBatch = lastFm.ScrobbleBatches.Single().Submissions;
        var lbBatch = listenBrainz.ScrobbleBatches.Single().Submissions;
        Assert.Equal(50, lastFmBatch.Count);
        Assert.Equal(50, lbBatch.Count);
        Assert.Equal("Track 0", lastFmBatch[0].Track.Title);
        Assert.Equal("Track 49", lastFmBatch[49].Track.Title);
        Assert.Equal("Track 0", lbBatch[0].Track.Title);
        Assert.Equal("Track 49", lbBatch[49].Track.Title);

        await using (var verifyDb = CreateDb(dbName, user))
        {
            var deliveredCount = await verifyDb.ScrobbleOutboxItems.CountAsync(i => i.Status == ScrobbleDeliveryStatus.Delivered);
            Assert.Equal(100, deliveredCount);
        }
    }

    [Fact]
    public async Task OutboxProcessor_ChunksLastFmGroupsAbove50Tracks()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var seedDb = CreateDb(dbName, user))
        {
            seedDb.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = user.Id,
                LastFmSessionKey = "sk-chunk",
            });
            for (var i = 0; i < 65; i++)
            {
                seedDb.ScrobbleOutboxItems.Add(new ScrobbleOutboxItem
                {
                    UserId = user.Id,
                    Provider = ScrobbleProvider.LastFm,
                    SongId = i + 1,
                    Title = $"Track {i}",
                    Artist = "Artist",
                    PlayedAtUtc = t0.AddSeconds(i),
                    Status = ScrobbleDeliveryStatus.Pending,
                    NextAttemptAtUtc = t0,
                    CreatedAtUtc = t0,
                });
            }
            await seedDb.SaveChangesAsync();
        }

        var lastFm = new StubLastFmClient(ScrobbleDeliveryOutcome.Ok());
        var saveChangesCalls = 0;
        await using (var db = CreateDb(dbName, user))
        {
            db.SavingChanges += (_, _) => saveChangesCalls++;
            var processor = new ScrobbleOutboxProcessor(
                db, lastFm, new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok()), NullLogger<ScrobbleOutboxProcessor>.Instance);
            Assert.Equal(65, await processor.ProcessDueBatchAsync(t0.AddMinutes(1), batchSize: 65));
        }

        Assert.Equal(1, saveChangesCalls);
        Assert.Equal([50, 15], lastFm.ScrobbleBatches.Select(b => b.Submissions.Count).ToArray());
    }

    [Fact]
    public async Task OutboxProcessor_DeliversMultipleUsersConcurrently_SlowUserDoesNotBlockFastUser()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var slowUser = MakeUser(Guid.NewGuid());
        var fastUser = MakeUser(Guid.NewGuid());
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var seedDb = CreateDb(dbName, slowUser))
        {
            seedDb.UserScrobbleSettings.AddRange(
                new UserScrobbleSettings { OwnerUserId = slowUser.Id, ListenBrainzToken = "slow-tok" },
                new UserScrobbleSettings { OwnerUserId = fastUser.Id, ListenBrainzToken = "fast-tok" });
            seedDb.ScrobbleOutboxItems.AddRange(
                new ScrobbleOutboxItem
                {
                    UserId = slowUser.Id,
                    Provider = ScrobbleProvider.ListenBrainz,
                    SongId = 1,
                    Title = "Slow Track",
                    Artist = "Artist",
                    PlayedAtUtc = t0,
                    Status = ScrobbleDeliveryStatus.Pending,
                    NextAttemptAtUtc = t0,
                    CreatedAtUtc = t0,
                },
                new ScrobbleOutboxItem
                {
                    UserId = fastUser.Id,
                    Provider = ScrobbleProvider.ListenBrainz,
                    SongId = 2,
                    Title = "Fast Track",
                    Artist = "Artist",
                    PlayedAtUtc = t0.AddSeconds(1),
                    Status = ScrobbleDeliveryStatus.Pending,
                    NextAttemptAtUtc = t0,
                    CreatedAtUtc = t0,
                });
            await seedDb.SaveChangesAsync();
        }

        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lb = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            onScrobbleBatch: async (_, token, _, _) =>
            {
                if (token == "slow-tok")
                {
                    await slowGate.Task;
                    return ScrobbleDeliveryOutcome.Ok();
                }

                fastCompleted.TrySetResult();
                return ScrobbleDeliveryOutcome.Ok();
            });

        await using var db = CreateDb(dbName, slowUser);
        var processor = new ScrobbleOutboxProcessor(db, new StubLastFmClient(ScrobbleDeliveryOutcome.Ok()), lb, NullLogger<ScrobbleOutboxProcessor>.Instance);
        var batchTask = processor.ProcessDueBatchAsync(t0.AddSeconds(5));

        // Fast user must complete while slow user is still blocked on slowGate.
        await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(batchTask.IsCompleted);

        slowGate.TrySetResult();
        Assert.Equal(2, await batchTask);

        var statuses = await db.ScrobbleOutboxItems.IgnoreQueryFilters().Select(i => i.Status).ToListAsync();
        Assert.All(statuses, s => Assert.Equal(ScrobbleDeliveryStatus.Delivered, s));
    }

    [Fact]
    public async Task OutboxProcessor_PermanentBatchFailure_FallsBackToPerItemDelivery()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var seedDb = CreateDb(dbName, user))
        {
            seedDb.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = user.Id,
                ListenBrainzToken = "lb-fallback",
            });
            seedDb.ScrobbleOutboxItems.AddRange(
                new ScrobbleOutboxItem
                {
                    UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1,
                    Title = "Valid 1", Artist = "Artist", PlayedAtUtc = t0,
                    Status = ScrobbleDeliveryStatus.Pending, NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                },
                new ScrobbleOutboxItem
                {
                    UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 2,
                    Title = "Malformed", Artist = "Artist", PlayedAtUtc = t0.AddSeconds(1),
                    Status = ScrobbleDeliveryStatus.Pending, NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                },
                new ScrobbleOutboxItem
                {
                    UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 3,
                    Title = "Valid 2", Artist = "Artist", PlayedAtUtc = t0.AddSeconds(2),
                    Status = ScrobbleDeliveryStatus.Pending, NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                });
            await seedDb.SaveChangesAsync();
        }

        var lb = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            onScrobbleBatch: (_, _, submissions, _) =>
            {
                var hasBad = submissions.Any(s => s.Track.Title == "Malformed");
                return Task.FromResult(hasBad
                    ? ScrobbleDeliveryOutcome.Permanent("Malformed track")
                    : ScrobbleDeliveryOutcome.Ok());
            });

        await using var db = CreateDb(dbName, user);
        var processor = new ScrobbleOutboxProcessor(db, new StubLastFmClient(ScrobbleDeliveryOutcome.Ok()), lb, NullLogger<ScrobbleOutboxProcessor>.Instance);
        Assert.Equal(3, await processor.ProcessDueBatchAsync(t0.AddSeconds(10)));

        var items = await db.ScrobbleOutboxItems.IgnoreQueryFilters().OrderBy(i => i.PlayedAtUtc).ToListAsync();
        Assert.Equal(
            [ScrobbleDeliveryStatus.Delivered, ScrobbleDeliveryStatus.Failed, ScrobbleDeliveryStatus.Delivered],
            items.Select(i => i.Status));
        Assert.Equal("Malformed track", items[1].LastError);
        Assert.All(items, i => Assert.Equal(1, i.AttemptCount));
    }

    [Fact]
    public async Task OutboxProcessor_MidBatchCancellation_PersistsCompletedGroupsBeforeThrowing()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var fastUser = MakeUser(Guid.NewGuid());
        var waitingUser = MakeUser(Guid.NewGuid());
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var seedDb = CreateDb(dbName, fastUser))
        {
            seedDb.UserScrobbleSettings.AddRange(
                new UserScrobbleSettings { OwnerUserId = fastUser.Id, ListenBrainzToken = "fast-tok" },
                new UserScrobbleSettings { OwnerUserId = waitingUser.Id, ListenBrainzToken = "wait-tok" });
            seedDb.ScrobbleOutboxItems.AddRange(
                new ScrobbleOutboxItem
                {
                    UserId = fastUser.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1,
                    Title = "Fast", Artist = "Artist", PlayedAtUtc = t0,
                    Status = ScrobbleDeliveryStatus.Pending, NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                },
                new ScrobbleOutboxItem
                {
                    UserId = waitingUser.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 2,
                    Title = "Waiting", Artist = "Artist", PlayedAtUtc = t0.AddSeconds(1),
                    Status = ScrobbleDeliveryStatus.Pending, NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                });
            await seedDb.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource();
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lb = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            onScrobbleBatch: async (_, token, _, ct) =>
            {
                if (token == "fast-tok")
                {
                    fastDone.TrySetResult();
                    return ScrobbleDeliveryOutcome.Ok();
                }

                waitStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return ScrobbleDeliveryOutcome.Ok();
            });

        await using (var db = CreateDb(dbName, fastUser))
        {
            var processor = new ScrobbleOutboxProcessor(db, new StubLastFmClient(ScrobbleDeliveryOutcome.Ok()), lb, NullLogger<ScrobbleOutboxProcessor>.Instance);
            var batchTask = processor.ProcessDueBatchAsync(t0.AddSeconds(10), ct: cts.Token);

            await Task.WhenAll(fastDone.Task, waitStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batchTask);
        }

        // Verify from a fresh DbContext that the completed user's delivery was persisted so it will never be re-sent.
        await using (var verifyDb = CreateDb(dbName, fastUser))
        {
            var fastItem = await verifyDb.ScrobbleOutboxItems.IgnoreQueryFilters().SingleAsync(i => i.UserId == fastUser.Id);
            var waitingItem = await verifyDb.ScrobbleOutboxItems.IgnoreQueryFilters().SingleAsync(i => i.UserId == waitingUser.Id);
            Assert.Equal(ScrobbleDeliveryStatus.Delivered, fastItem.Status);
            Assert.Equal(ScrobbleDeliveryStatus.Pending, waitingItem.Status);
            Assert.Equal(0, waitingItem.AttemptCount);
        }
    }

    [Fact]
    public async Task RetryFailedQueue_RequeuesConnectedProviders_SkipsDisconnected_AndIsolatesUsers()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var otherUser = MakeUser();
        var t0 = DateTime.UtcNow.AddHours(-2);
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions { ApiKey = "k", ApiSecret = "s" });
        var signal = new ScrobbleWakeSignal();

        await using (var db = CreateDb(dbName, user))
        {
            db.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = user.Id,
                ListenBrainzToken = "lb-valid",
                ListenBrainzUsername = "alex_lb",
                // Last.fm intentionally disconnected
            });
            db.ScrobbleOutboxItems.AddRange(
                new ScrobbleOutboxItem
                {
                    UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1,
                    Title = "Failed LB", Artist = "Artist", PlayedAtUtc = t0,
                    Status = ScrobbleDeliveryStatus.Failed, AttemptCount = 12,
                    LastError = "HTTP 503", NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                },
                new ScrobbleOutboxItem
                {
                    UserId = user.Id, Provider = ScrobbleProvider.LastFm, SongId = 2,
                    Title = "Failed Disconnected LastFm", Artist = "Artist", PlayedAtUtc = t0,
                    Status = ScrobbleDeliveryStatus.Failed, AttemptCount = 5,
                    LastError = "Invalid session", NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                },
                new ScrobbleOutboxItem
                {
                    UserId = otherUser.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 3,
                    Title = "Other User Failed", Artist = "Artist", PlayedAtUtc = t0,
                    Status = ScrobbleDeliveryStatus.Failed, AttemptCount = 12,
                    LastError = "Other error", NextAttemptAtUtc = t0, CreatedAtUtc = t0,
                });
            await db.SaveChangesAsync();

            var beforeRetry = DateTime.UtcNow;
            var result = await ScrobblingEndpoints.RetryFailedQueue(db, signal, lastFmOpts, CancellationToken.None);
            var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(result);

            Assert.Equal(1, ok.Value!.Queue.PendingCount);
            Assert.Equal(1, ok.Value.Queue.FailedCount);

            var all = await db.ScrobbleOutboxItems.IgnoreQueryFilters().OrderBy(i => i.SongId).ToListAsync();
            // Song 1 (connected ListenBrainz): reset to Pending
            Assert.Equal(ScrobbleDeliveryStatus.Pending, all[0].Status);
            Assert.Equal(0, all[0].AttemptCount);
            Assert.Null(all[0].LastError);
            Assert.True(all[0].NextAttemptAtUtc >= beforeRetry);

            // Song 2 (disconnected Last.fm): untouched
            Assert.Equal(ScrobbleDeliveryStatus.Failed, all[1].Status);
            Assert.Equal(5, all[1].AttemptCount);

            // Song 3 (other user): untouched
            Assert.Equal(ScrobbleDeliveryStatus.Failed, all[2].Status);
            Assert.Equal(12, all[2].AttemptCount);
        }
    }

    [Fact]
    public async Task ProcessNowPlaying_DispatchesBothProvidersInParallel_AndIsolatesErrors()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        await using (var seedDb = CreateDb(dbName, user))
        {
            seedDb.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = user.Id,
                LastFmSessionKey = "sk-np",
                ListenBrainzToken = "lb-np",
                SendNowPlaying = true,
            });
            await seedDb.SaveChangesAsync();
        }

        var lastFmGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lbReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lastFm = new StubLastFmClient(
            ScrobbleDeliveryOutcome.Ok(),
            onNowPlaying: async (_, _, _) =>
            {
                await lastFmGate.Task;
                throw new HttpRequestException("Simulated Last.fm failure");
            });
        var lb = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            onNowPlaying: (_, _, _, _) =>
            {
                lbReached.TrySetResult();
                return Task.FromResult(ScrobbleDeliveryOutcome.Ok());
            });

        var track = new ScrobbleTrackPayload(1, "Nights", "Frank Ocean", "Blonde", null, 9, 307, null, null);
        await using var db = CreateDb(dbName, user);
        var processor = new ScrobbleOutboxProcessor(db, lastFm, lb, NullLogger<ScrobbleOutboxProcessor>.Instance);

        var npTask = processor.ProcessNowPlayingAsync(new NowPlayingWorkItem(user.Id, track), CancellationToken.None);

        // ListenBrainz must be invoked while Last.fm is still blocked on lastFmGate.
        await lbReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(npTask.IsCompleted);

        lastFmGate.TrySetResult();
        await npTask;
    }

    [Fact]
    public async Task ClearFailedQueue_CancelsOnlyCallersFailedRows()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var otherUser = MakeUser();
        var now = DateTime.UtcNow;
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        await using var db = CreateDb(dbName, user);
        db.ScrobbleOutboxItems.AddRange(
            new ScrobbleOutboxItem
            {
                UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1,
                Title = "Failed", Artist = "Artist", PlayedAtUtc = now,
                Status = ScrobbleDeliveryStatus.Failed, LastError = "HTTP 503",
                NextAttemptAtUtc = now, CreatedAtUtc = now,
            },
            new ScrobbleOutboxItem
            {
                UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 2,
                Title = "Pending", Artist = "Artist", PlayedAtUtc = now,
                Status = ScrobbleDeliveryStatus.Pending,
                NextAttemptAtUtc = now, CreatedAtUtc = now,
            },
            new ScrobbleOutboxItem
            {
                UserId = otherUser.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 3,
                Title = "Other Failed", Artist = "Artist", PlayedAtUtc = now,
                Status = ScrobbleDeliveryStatus.Failed, LastError = "Other error",
                NextAttemptAtUtc = now, CreatedAtUtc = now,
            });
        await db.SaveChangesAsync();

        var result = await ScrobblingEndpoints.ClearFailedQueue(db, lastFmOpts, CancellationToken.None);
        var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(result);

        Assert.Equal(1, ok.Value!.Queue.PendingCount);
        Assert.Equal(0, ok.Value.Queue.FailedCount);
        Assert.Null(ok.Value.Queue.LastError);

        var all = await db.ScrobbleOutboxItems.IgnoreQueryFilters().OrderBy(i => i.SongId).ToListAsync();
        Assert.Equal(ScrobbleDeliveryStatus.Cancelled, all[0].Status);
        Assert.Equal(ScrobbleDeliveryStatus.Pending, all[1].Status);
        Assert.Equal(ScrobbleDeliveryStatus.Failed, all[2].Status);
    }

    [Fact]
    public async Task DisconnectingProvider_CancelsFailedRowsForThatProvider()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var now = DateTime.UtcNow;
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        await using var db = CreateDb(dbName, user);
        db.UserScrobbleSettings.Add(new UserScrobbleSettings
        {
            OwnerUserId = user.Id,
            LastFmSessionKey = "sk-1",
            ListenBrainzToken = "lb-1",
        });
        db.ScrobbleOutboxItems.AddRange(
            new ScrobbleOutboxItem
            {
                UserId = user.Id, Provider = ScrobbleProvider.ListenBrainz, SongId = 1,
                Title = "Failed LB", Artist = "B", PlayedAtUtc = now, Status = ScrobbleDeliveryStatus.Failed,
                LastError = "HTTP 503", NextAttemptAtUtc = now, CreatedAtUtc = now,
            },
            new ScrobbleOutboxItem
            {
                UserId = user.Id, Provider = ScrobbleProvider.LastFm, SongId = 2,
                Title = "Failed LFM", Artist = "B", PlayedAtUtc = now, Status = ScrobbleDeliveryStatus.Failed,
                LastError = "Last.fm error", NextAttemptAtUtc = now, CreatedAtUtc = now,
            });
        await db.SaveChangesAsync();

        var result = await ScrobblingEndpoints.DisconnectListenBrainz(db, lastFmOpts, CancellationToken.None);
        var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(result);
        Assert.Equal(1, ok.Value!.Queue.FailedCount);

        var items = await db.ScrobbleOutboxItems.OrderBy(i => i.SongId).ToListAsync();
        Assert.Equal(ScrobbleDeliveryStatus.Cancelled, items[0].Status);
        Assert.Equal(ScrobbleDeliveryStatus.Failed, items[1].Status);
    }

    [Fact]
    public async Task SaveListenBrainz_RejectsInvalidTokenWithoutOverwritingExisting_AndPersistsUsernameOnSuccess()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        await using var db = CreateDb(dbName, user);
        var validClient = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            validateResult: new ScrobbleConnectionTestResult(true, "verified_user", null));

        var initialSave = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest(null, "working-token"),
            db, new FixedCurrentUserAccessor(user), validClient, lastFmOpts, CancellationToken.None);
        var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(initialSave);
        Assert.True(ok.Value!.ListenBrainzConnected);
        Assert.Equal("verified_user", ok.Value.ListenBrainzUsername);

        // Attempt to replace with an invalid token -> HTTP 400 and original token/username remain intact.
        var invalidClient = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            validateResult: new ScrobbleConnectionTestResult(false, null, "Invalid ListenBrainz user token."));

        var badSave = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest(null, "bad-token"),
            db, new FixedCurrentUserAccessor(user), invalidClient, lastFmOpts, CancellationToken.None);
        Assert.Equal(400, (badSave as IStatusCodeHttpResult)?.StatusCode);

        var saved = await db.UserScrobbleSettings.SingleAsync();
        Assert.Equal("working-token", saved.ListenBrainzToken);
        Assert.Equal("verified_user", saved.ListenBrainzUsername);
    }

    [Fact]
    public async Task ListenBrainz_RejectsCrossOriginSavedTokenReuse_ForSaveAndTest()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var admin = MakeUser(role: UserRole.Admin);
        var accessor = new FixedCurrentUserAccessor(admin);
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        await using var db = CreateDb(dbName, admin);
        db.UserScrobbleSettings.Add(new UserScrobbleSettings
        {
            OwnerUserId = admin.Id,
            ListenBrainzBaseUrl = "https://lb.example.org",
            ListenBrainzToken = "saved-secret-token",
            ListenBrainzUsername = "saved_user",
        });
        await db.SaveChangesAsync();

        var client = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());

        var saveResult = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest("https://other.example.org", null),
            db, accessor, client, lastFmOpts, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(saveResult).StatusCode);
        var savePayload = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(saveResult).Value);
        Assert.Equal("Enter a user token when changing the ListenBrainz server URL.", savePayload.GetProperty("message").GetString());

        var testResult = await ScrobblingEndpoints.TestListenBrainz(
            new TestListenBrainzRequest("https://other.example.org", null),
            db, accessor, client, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(testResult).StatusCode);
        var testPayload = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(testResult).Value);
        Assert.False(testPayload.GetProperty("ok").GetBoolean());
        Assert.Equal("Enter a user token when testing a different server URL.", testPayload.GetProperty("error").GetString());

        Assert.Empty(client.ValidationCalls);
        var saved = await db.UserScrobbleSettings.SingleAsync();
        Assert.Equal("https://lb.example.org", saved.ListenBrainzBaseUrl);
        Assert.Equal("saved-secret-token", saved.ListenBrainzToken);
    }

    [Fact]
    public async Task ListenBrainz_AllowsSameOriginSavedTokenReuse_ForSaveAndTest()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var admin = MakeUser(role: UserRole.Admin);
        var accessor = new FixedCurrentUserAccessor(admin);
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        await using var db = CreateDb(dbName, admin);
        db.UserScrobbleSettings.Add(new UserScrobbleSettings
        {
            OwnerUserId = admin.Id,
            ListenBrainzBaseUrl = "https://lb.example.org",
            ListenBrainzToken = "saved-secret-token",
            ListenBrainzUsername = "old_user",
        });
        await db.SaveChangesAsync();

        var testClient = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            validateResult: new ScrobbleConnectionTestResult(true, "tested_user", null));
        var testResult = await ScrobblingEndpoints.TestListenBrainz(
            new TestListenBrainzRequest("https://lb.example.org/custom-path/", null),
            db, accessor, testClient, CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(testResult).StatusCode);
        var testCall = Assert.Single(testClient.ValidationCalls);
        Assert.Equal(("https://lb.example.org/custom-path", "saved-secret-token"), testCall);
        Assert.Equal("tested_user", (await db.UserScrobbleSettings.SingleAsync()).ListenBrainzUsername);

        var saveClient = new StubListenBrainzClient(
            ScrobbleDeliveryOutcome.Ok(),
            validateResult: new ScrobbleConnectionTestResult(true, "saved_user", null));
        var saveResult = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest("https://lb.example.org/api/", null),
            db, accessor, saveClient, lastFmOpts, CancellationToken.None);
        var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(saveResult);
        var saveCall = Assert.Single(saveClient.ValidationCalls);
        Assert.Equal(("https://lb.example.org/api", "saved-secret-token"), saveCall);
        Assert.Equal("https://lb.example.org/api", ok.Value!.ListenBrainzBaseUrl);
        Assert.Equal("saved_user", ok.Value.ListenBrainzUsername);

        var updated = await db.UserScrobbleSettings.SingleAsync();
        Assert.Equal("https://lb.example.org/api", updated.ListenBrainzBaseUrl);
        Assert.Equal("saved-secret-token", updated.ListenBrainzToken);
        Assert.Equal("saved_user", updated.ListenBrainzUsername);
    }

    [Fact]
    public async Task ListenBrainz_NullBaseUrlHandling_DiffersBetweenSaveAndTest()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var admin = MakeUser(role: UserRole.Admin);
        var accessor = new FixedCurrentUserAccessor(admin);
        var lastFmOpts = new StaticOptionsMonitor<LastFmOptions>(new LastFmOptions());

        await using var db = CreateDb(dbName, admin);

        // Null body on SaveListenBrainz is rejected; missing saved token returns handler-specific errors.
        var noSettingsClient = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());
        var nullBodySave = await ScrobblingEndpoints.SaveListenBrainz(
            null, db, accessor, noSettingsClient, lastFmOpts, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(nullBodySave).StatusCode);
        Assert.Equal(
            "Request body required.",
            JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(nullBodySave).Value).GetProperty("message").GetString());

        var missingTokenSave = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest(null, null), db, accessor, noSettingsClient, lastFmOpts, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(missingTokenSave).StatusCode);
        Assert.Equal(
            "A ListenBrainz user token is required.",
            JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(missingTokenSave).Value).GetProperty("message").GetString());

        var missingTokenTest = await ScrobblingEndpoints.TestListenBrainz(
            null, db, accessor, noSettingsClient, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(missingTokenTest).StatusCode);
        Assert.Equal(
            "Enter a ListenBrainz user token to test.",
            JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(missingTokenTest).Value).GetProperty("error").GetString());

        // Seed a saved custom server URL.
        db.UserScrobbleSettings.Add(new UserScrobbleSettings
        {
            OwnerUserId = admin.Id,
            ListenBrainzBaseUrl = "https://lb.example.org",
            ListenBrainzToken = "saved-custom-token",
            ListenBrainzUsername = "custom_user",
        });
        await db.SaveChangesAsync();

        // TestListenBrainz falls back to the saved URL when body is null or BaseUrl is null.
        var testClient = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());
        var testNullBody = await ScrobblingEndpoints.TestListenBrainz(
            null, db, accessor, testClient, CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(testNullBody).StatusCode);

        var testNullUrl = await ScrobblingEndpoints.TestListenBrainz(
            new TestListenBrainzRequest(null, null), db, accessor, testClient, CancellationToken.None);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(testNullUrl).StatusCode);
        Assert.Equal(
            [("https://lb.example.org", "saved-custom-token"), ("https://lb.example.org", "saved-custom-token")],
            testClient.ValidationCalls.ToArray());

        // Blank (non-null) BaseUrl in TestListenBrainz normalizes to default URL instead of falling back to saved URL.
        var testBlankUrl = await ScrobblingEndpoints.TestListenBrainz(
            new TestListenBrainzRequest("", null), db, accessor, testClient, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(testBlankUrl).StatusCode);
        Assert.Equal(
            "Enter a user token when testing a different server URL.",
            JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(testBlankUrl).Value).GetProperty("error").GetString());

        // SaveListenBrainz normalizes null BaseUrl to DefaultListenBrainzBaseUrl (rejecting saved custom-origin token reuse).
        var saveClient = new StubListenBrainzClient(ScrobbleDeliveryOutcome.Ok());
        var saveNullUrlWithoutToken = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest(null, null), db, accessor, saveClient, lastFmOpts, CancellationToken.None);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(saveNullUrlWithoutToken).StatusCode);
        Assert.Equal(
            "Enter a user token when changing the ListenBrainz server URL.",
            JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(saveNullUrlWithoutToken).Value).GetProperty("message").GetString());
        Assert.Empty(saveClient.ValidationCalls);

        // Providing a new token with null BaseUrl saves against DefaultListenBrainzBaseUrl and clears custom ListenBrainzBaseUrl.
        var saveNullUrlWithToken = await ScrobblingEndpoints.SaveListenBrainz(
            new SaveListenBrainzRequest(null, "new-default-token"), db, accessor, saveClient, lastFmOpts, CancellationToken.None);
        var ok = Assert.IsType<Ok<ScrobblingStatusResponse>>(saveNullUrlWithToken);
        var call = Assert.Single(saveClient.ValidationCalls);
        Assert.Equal((UserScrobbleSettings.DefaultListenBrainzBaseUrl, "new-default-token"), call);
        Assert.Equal(UserScrobbleSettings.DefaultListenBrainzBaseUrl, ok.Value!.ListenBrainzBaseUrl);
        Assert.Null((await db.UserScrobbleSettings.SingleAsync()).ListenBrainzBaseUrl);
    }

    [Fact]
    public async Task LastFmCallback_EmitsAllowlistedErrorCodes()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var user = MakeUser();
        var dp = DataProtectionProvider.Create("MusicHoarder-Test");
        var frontendOpts = new StaticOptionsMonitor<FrontendOptions>(new FrontendOptions
        {
            PublicBaseUrl = "https://music.example.com",
        });
        var failingLastFm = new StubLastFmClient(
            ScrobbleDeliveryOutcome.Ok(),
            new LastFmSessionResult(false, null, null, "Raw upstream Last.fm error message"));

        await using var db = CreateDb(dbName, user);

        // Missing token -> missing_token
        var http1 = new DefaultHttpContext();
        var r1 = await ScrobblingEndpoints.LastFmCallback(
            null, "some-state", http1, db, new FixedCurrentUserAccessor(user), dp, failingLastFm, frontendOpts, CancellationToken.None);
        var redir1 = Assert.IsType<RedirectHttpResult>(r1);
        Assert.EndsWith("lastfm_error=missing_token", redir1.Url);

        // Invalid state -> invalid_state
        var http2 = new DefaultHttpContext();
        var r2 = await ScrobblingEndpoints.LastFmCallback(
            "tok", "tampered-state", http2, db, new FixedCurrentUserAccessor(user), dp, failingLastFm, frontendOpts, CancellationToken.None);
        var redir2 = Assert.IsType<RedirectHttpResult>(r2);
        Assert.EndsWith("lastfm_error=invalid_state", redir2.Url);

        // Session exchange failure -> session_failed (never leaks raw upstream error)
        var protector = dp.CreateProtector("MusicHoarder.LastFm.OAuthState.v1").ToTimeLimitedDataProtector();
        var validState = protector.Protect(user.Id.ToString("N"), TimeSpan.FromMinutes(15));
        var http3 = new DefaultHttpContext();
        var r3 = await ScrobblingEndpoints.LastFmCallback(
            "tok", validState, http3, db, new FixedCurrentUserAccessor(user), dp, failingLastFm, frontendOpts, CancellationToken.None);
        var redir3 = Assert.IsType<RedirectHttpResult>(r3);
        Assert.EndsWith("lastfm_error=session_failed", redir3.Url);
        Assert.DoesNotContain("Raw upstream", redir3.Url);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FixedCurrentUserAccessor(CurrentUser? user) : ICurrentUserAccessor
    {
        public CurrentUser? User => user;
        public Guid UserId => user?.Id ?? Guid.Empty;
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class PrefixSecretProtector : ISecretColumnProtector
    {
        public int ProtectCalls { get; private set; }
        public string Protect(string plaintext)
        {
            ProtectCalls++;
            return "enc:" + plaintext;
        }
        public string Unprotect(string stored) => stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : stored;
        public bool IsProtected(string stored) => stored.StartsWith("enc:", StringComparison.Ordinal);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> sync)
            : this(req => Task.FromResult(sync(req))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class StubLibraryScopeResolver((SongScrobbleRef Song, LibrarySlice Slice)? result) : ILibraryScopeResolver
    {
        public Task<ILibraryScope> ResolveAsync(MusicHoarderDbContext db, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<(SongMetadata Song, LibrarySlice Slice)?> ResolveSongAsync(MusicHoarderDbContext db, int songId, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<(SongScrobbleRef Song, LibrarySlice Slice)?> ResolveSongForScrobbleAsync(MusicHoarderDbContext db, int songId, CancellationToken ct) =>
            Task.FromResult(result);
    }

    private sealed class StubLastFmClient(
        ScrobbleDeliveryOutcome scrobbleOutcome,
        LastFmSessionResult? sessionResult = null,
        Func<string, IReadOnlyList<ScrobbleSubmission>, CancellationToken, Task<ScrobbleDeliveryOutcome>>? onScrobbleBatch = null,
        Func<string, ScrobbleTrackPayload, CancellationToken, Task<ScrobbleDeliveryOutcome>>? onNowPlaying = null) : ILastFmScrobbleClient
    {
        public string? LastCallbackUrl { get; private set; }
        public ConcurrentQueue<(string SessionKey, IReadOnlyList<ScrobbleSubmission> Submissions)> ScrobbleBatches { get; } = new();

        public string BuildAuthorizeUrl(string callbackUrl)
        {
            LastCallbackUrl = callbackUrl;
            return $"https://www.last.fm/api/auth/?api_key=k&cb={Uri.EscapeDataString(callbackUrl)}";
        }

        public Task<LastFmSessionResult> GetSessionAsync(string token, CancellationToken ct) =>
            Task.FromResult(sessionResult ?? new LastFmSessionResult(false, null, null, "not stubbed"));

        public Task<ScrobbleConnectionTestResult> TestConnectionAsync(string sessionKey, CancellationToken ct) =>
            Task.FromResult(new ScrobbleConnectionTestResult(true, "alex_fm", null));

        public Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(string sessionKey, ScrobbleTrackPayload track, CancellationToken ct) =>
            onNowPlaying is not null
                ? onNowPlaying(sessionKey, track, ct)
                : Task.FromResult(scrobbleOutcome);

        public Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(string sessionKey, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct)
        {
            ScrobbleBatches.Enqueue((sessionKey, submissions));
            return onScrobbleBatch is not null
                ? onScrobbleBatch(sessionKey, submissions, ct)
                : Task.FromResult(scrobbleOutcome);
        }
    }

    private sealed class StubListenBrainzClient(
        ScrobbleDeliveryOutcome outcome,
        string? throwsForToken = null,
        Func<string, string, IReadOnlyList<ScrobbleSubmission>, CancellationToken, Task<ScrobbleDeliveryOutcome>>? onScrobbleBatch = null,
        Func<string, string, ScrobbleTrackPayload, CancellationToken, Task<ScrobbleDeliveryOutcome>>? onNowPlaying = null,
        ScrobbleConnectionTestResult? validateResult = null) : IListenBrainzScrobbleClient
    {
        public ConcurrentQueue<string> SentTokens { get; } = new();
        public ConcurrentQueue<(string BaseUrl, string Token)> ValidationCalls { get; } = new();
        public ConcurrentQueue<(string Token, IReadOnlyList<ScrobbleSubmission> Submissions)> ScrobbleBatches { get; } = new();

        public Task<ScrobbleConnectionTestResult> ValidateTokenAsync(string baseUrl, string token, CancellationToken ct)
        {
            ValidationCalls.Enqueue((baseUrl, token));
            return Task.FromResult(validateResult ?? new ScrobbleConnectionTestResult(true, "alex_lb", null));
        }

        public Task<ScrobbleDeliveryOutcome> UpdateNowPlayingAsync(string baseUrl, string token, ScrobbleTrackPayload track, CancellationToken ct) =>
            onNowPlaying is not null
                ? onNowPlaying(baseUrl, token, track, ct)
                : Task.FromResult(outcome);

        public Task<ScrobbleDeliveryOutcome> ScrobbleBatchAsync(string baseUrl, string token, IReadOnlyList<ScrobbleSubmission> submissions, CancellationToken ct)
        {
            SentTokens.Enqueue(token);
            ScrobbleBatches.Enqueue((token, submissions));
            if (token == throwsForToken)
                throw new FormatException("The format of the value is invalid.");

            return onScrobbleBatch is not null
                ? onScrobbleBatch(baseUrl, token, submissions, ct)
                : Task.FromResult(outcome);
        }
    }
}
