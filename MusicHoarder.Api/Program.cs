using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Observability;
using MusicHoarder.Api.OpenApi;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Settings.Instance;
using MusicHoarder.ServiceDefaults;
using OpenTelemetry.Logs;
using Scalar.AspNetCore;

// A one-off maintenance command runs against the same configuration and services, without starting the
// web host or any background work. Its own arguments are not configuration.
LyricsProbeShiftRepairCommand.Arguments? maintenance = null;
if (LyricsProbeShiftRepairCommand.Matches(args))
{
    if (!LyricsProbeShiftRepairCommand.TryParse(args, Console.Out, out var parsed))
        return 2;
    maintenance = parsed;
}
var builder = WebApplication.CreateBuilder(maintenance is null ? args : []);
if (maintenance is not null)
    LyricsProbeShiftRepairCommand.QuietLogging(builder.Services);

// Raise the thread-pool floor before anything else starts. The pipeline workers run synchronous
// TagLib file I/O (FileScanner, TagLibLibraryTagWriter) under high Parallel.ForEachAsync
// parallelism across several concurrent stages, which blocks pool threads. On a low-vCPU host the
// pool grows only ~1 thread/sec, so without a floor those blocked workers crowd out Kestrel
// request continuations (e.g. /api/auth/me) and the UI hangs while CPU stays low. Derive the floor
// from the configured worker concurrency plus headroom for request handling so it scales with the
// concurrency knobs. Values mirror MusicEnricherOptions defaults.
var enricher = builder.Configuration.GetSection("MusicEnricher");
var smbConcurrency = enricher.GetValue("SmbConcurrency", 8);
var fingerprintConcurrency = enricher.GetValue("FingerprintConcurrency", 8);
var libraryBuilderConcurrency = enricher.GetValue("LibraryBuilderWorkerConcurrency", 2);
var minThreads = Math.Max(
    32,
    (smbConcurrency * 2) + fingerprintConcurrency + (libraryBuilderConcurrency * 2) + 8);
ThreadPool.SetMinThreads(minThreads, minThreads);

builder.AddServiceDefaults();

// The console sender prints live sign-in and invite links. They stay on the console, where the
// owner of an instance without email delivery reads them, and never reach a telemetry backend or
// the in-app diagnostics log buffer.
builder.Logging.AddFilter<OpenTelemetryLoggerProvider>(typeof(ConsoleMagicLinkSender).FullName, LogLevel.None);

var logRedactor = new LogRedactor(builder.Configuration);
var logBuffer = new InMemoryLogBuffer(logRedactor);
builder.Services.AddSingleton(logRedactor);
builder.Services.AddSingleton(logBuffer);
builder.Logging.AddProvider(new InMemoryLogBufferProvider(logBuffer));
builder.Logging.AddFilter<InMemoryLogBufferProvider>(typeof(ConsoleMagicLinkSender).FullName, LogLevel.None);
builder.Logging.AddFilter<InMemoryLogBufferProvider>("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);

builder.Services.AddMusicHoarderServices();

// Register the DbContext ourselves (non-pooled) so we can use a second constructor that takes
// ICurrentUserAccessor for per-user EF global query filters. Then call EnrichNpgsqlDbContext to
// apply Aspire's connection-string + OpenTelemetry wiring on top.
builder.Services.AddSingleton<RebuildOnMetadataChangeInterceptor>();
builder.Services.AddDbContext<MusicHoarderDbContext>((sp, options) =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    options.UseNpgsql(DatabaseConnections.Tuned(configuration.GetConnectionString("musichoarderdb")));
    options.AddInterceptors(sp.GetRequiredService<RebuildOnMetadataChangeInterceptor>());
});
builder.EnrichNpgsqlDbContext<MusicHoarderDbContext>();

builder.Services.AddOpenApi(options =>
{
    // .NET 11 defaults to OpenAPI 3.2. Stay on 3.1, which every spec tool reads, until there is a
    // reason to move.
    options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
    options.AddDocumentTransformer<CookieSecuritySchemeTransformer>();
});

// Last, so the saved settings layer sits above every other configuration source.
builder.Configuration.AddInstanceSettings();

var app = builder.Build();
if (maintenance is not null)
{
    await using (app)
    {
        await app.LoadInstanceSettingsAsync();
        return await LyricsProbeShiftRepairCommand.RunFromConsoleAsync(app.Services, maintenance);
    }
}

// Observable instruments exist only once their owner is built, and nothing else asks for it.
app.Services.GetRequiredService<MusicHoarder.Api.BackgroundWork.BackgroundWorkMetrics>();

app.MapDefaultEndpoints();

await app.ApplyPendingMigrationsAsync();
await app.LoadInstanceSettingsAsync();

// Capability banner: one line summarizing resolved optional-subsystem state, so an operator can see at
// a glance what's actually on (several of these are gated by keys/flags that are easy to misconfigure).
{
    var me = app.Services.GetRequiredService<IOptions<MusicEnricherOptions>>().Value;
    var qg = app.Services.GetRequiredService<IOptions<QualityGradingOptions>>().Value;
    app.Logger.LogInformation(
        "Capabilities — AutoStartPipeline={AutoStart}, AutoScan={AutoScanMinutes}m(settle={SettleSeconds}s), " +
        "SpotifyProvider={Spotify}, AcoustID={AcoustId}, " +
        "WishlistDownloads={Wishlist}(auto={AutoDl}), QualityGrading={Grading}(configured={GradingConfigured}), " +
        "CanonicalAlbumFetch={Canonical}, ExternalCoverArt={Cover}",
        me.AutoStartPipeline,
        me.AutoScanIntervalMinutes, me.ScanSettleSeconds,
        me.EnableSpotifyApiProvider,
        !string.IsNullOrWhiteSpace(me.AcoustIdApiKey),
        me.EnableWishlistDownloads, me.AutoDownloadWishlist,
        qg.Enabled, qg.IsConfigured,
        me.EnableCanonicalAlbumFetch,
        me.EnableExternalCoverArtFetch);

    // Not a hard validation failure (the downloader simply idles), but surface it so an operator who
    // enabled downloads notices the missing staging directory rather than wondering why nothing fetches.
    if (me.EnableWishlistDownloads && string.IsNullOrWhiteSpace(me.DownloadDirectory))
        app.Logger.LogWarning(
            "MusicEnricher:EnableWishlistDownloads is on but DownloadDirectory is empty — the download worker will idle until it's set.");

    // Discoverability (issue #393): with no Resend key the console sender is active, and self-hosters
    // grep the logs for their sign-in link at boot — before any link exists. Announce the mode so that
    // grep finds an explanation instead of silence ("Magic-link" matches `grep -i magic`).
    var magicLinkSender = app.Services.GetRequiredService<IMagicLinkSender>();
    if (magicLinkSender.IsConsoleFallback)
        app.Logger.LogInformation(
            "Magic-link sign-in: no email service configured (Resend API key is blank) — sign-in links " +
            "will be WRITTEN TO THIS LOG when requested on the login page. Find them with: " +
            "docker compose logs api | grep -i magic");
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options
        .AddPreferredSecuritySchemes(CookieSecuritySchemeTransformer.SchemeId));
}

// No app-level HTTPS redirection: in deployment TLS terminates at the reverse proxy
// (Traefik/Dokploy) and the API only listens on HTTP, so UseHttpsRedirection can't
// resolve an HTTPS port and just logs "Failed to determine the https port for redirect".

// First, so every log line a request causes (auth included) carries its id. See RequestIdMiddleware.
app.UseMiddleware<RequestIdMiddleware>();
app.UseMiddleware<AuthenticationMiddleware>();
app.UseMiddleware<RequireAuthMiddleware>();
app.UseMiddleware<DemoReadOnlyMiddleware>();
app.UseMiddleware<MemberWriteGuardMiddleware>();

app.MapMusicHoarderEndpoints();

// Before the port opens, so the health check that ends a deploy waits for it. A developer restarting
// the API all day would rather have the start-up time back.
if (!app.Environment.IsDevelopment())
    await app.WarmUpAsync();

app.Run();
return 0;
