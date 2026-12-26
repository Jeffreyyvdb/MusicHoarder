using System.IO.Compression;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Observability;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.SystemHealth;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class SystemEndpointsTests
{
    public static TheoryData<string> SystemPaths => new()
    {
        "/api/system/health",
        "/api/system/logs",
        "/api/system/support-bundle",
    };

    [Theory]
    [MemberData(nameof(SystemPaths))]
    public async Task Non_admin_and_demo_receive_403_on_all_system_endpoints(string path)
    {
        foreach (var caller in new[] { TestCurrentUserAccessor.FriendUser, TestCurrentUserAccessor.DemoUser })
        {
            var outcome = await RouteHarness.SendAsync(caller, "GET", path);
            Assert.Equal(StatusCodes.Status403Forbidden, outcome.Status);
            Assert.True(outcome.Refused);
        }
    }

    [Fact]
    public async Task Admin_can_download_redacted_support_bundle_zip_with_zero_secrets()
    {
        const string resendSecret = "re_live_secret_bundle_987654321";
        const string spotifySecret = "spotify_secret_bundle_987654321";
        const string magicToken = "magic_bundle_token_987654321";

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Resend:ApiKey"] = resendSecret,
                ["Spotify:ClientSecret"] = spotifySecret,
            })
            .Build();

        var redactor = new LogRedactor(config);
        var buffer = new InMemoryLogBuffer(redactor);
        using (var provider = new InMemoryLogBufferProvider(buffer))
        {
            provider.CreateLogger(typeof(ConsoleMagicLinkSender).FullName!)
                .LogInformation("[MAGIC LINK] https://music.example/auth/consume?token={Token}", magicToken);
            provider.CreateLogger("MusicHoarder.Api.Download.WishlistDownloader")
                .LogWarning("Failed with key {Key} and secret {Secret}", resendSecret, spotifySecret);
        }

        var report = new SystemHealthReport(
            CheckedAtUtc: new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc),
            Cached: false,
            CacheTtlSeconds: 30,
            OverallStatus: "warning",
            Checks:
            [
                new SystemHealthCheckItem("fpcalc", "fpcalc", "binary", "pass", "Healthy", "v1.5.1", null, null),
            ],
            StartupWarnings: [],
            Capabilities: new SystemCapabilitiesSnapshot(
                AppVersion: "2.5.0",
                AutoStartPipeline: true,
                AutoScanIntervalMinutes: 15,
                ScanSettleSeconds: 30,
                SpotifyProviderEnabled: true,
                AcoustIdConfigured: true,
                WishlistDownloadsEnabled: true,
                AutoDownloadWishlist: false,
                QualityGradingEnabled: false,
                QualityGradingConfigured: false,
                CanonicalAlbumFetchEnabled: true,
                ExternalCoverArtEnabled: true,
                MagicLinkConsoleFallback: false,
                SlskdConfigured: false,
                StorageMode: "Split"));

        var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        var accessor = new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser);
        await using var db = new MusicHoarderDbContext(dbOptions, accessor);
        var song = TestSongs.New("/music/source/track.flac");
        song.OwnerUserId = TestUsers.OwnerId;
        song.EnrichmentError = $"Upstream failed with {spotifySecret}";
        song.EnrichmentLastAttemptedAtUtc = DateTime.UtcNow;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var (status, contentType, bytes) = await InvokeSupportBundleAsync(
            accessor, db, redactor, buffer, report);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("application/zip", contentType);

        using var ms = new MemoryStream(bytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        var entryNames = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
        Assert.Equal(["capabilities.json", "health.json", "logs.txt", "pipeline-summary.json"], entryNames);

        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var content = await reader.ReadToEndAsync();
            Assert.DoesNotContain(resendSecret, content);
            Assert.DoesNotContain(spotifySecret, content);
            Assert.DoesNotContain(magicToken, content);
        }
    }

    private static async Task<(int Status, string? ContentType, byte[] Body)> InvokeSupportBundleAsync(
        ICurrentUserAccessor accessor,
        MusicHoarderDbContext db,
        LogRedactor redactor,
        InMemoryLogBuffer buffer,
        SystemHealthReport report)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(accessor);
        builder.Services.AddSingleton(redactor);
        builder.Services.AddSingleton(buffer);
        builder.Services.AddSingleton<ISystemHealthService>(new StubHealthService(report));
        builder.Services.AddSingleton<IDirectoryAvailability>(new StubDirectoryAvailability());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped(_ => db);
        await using var app = builder.Build();
        app.MapSystemEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/api/system/support-bundle");

        var ctx = new DefaultHttpContext
        {
            RequestServices = app.Services,
            Response = { Body = new MemoryStream() },
        };
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/system/support-bundle";
        var requestDelegate = endpoint.RequestDelegate!;
        await requestDelegate(ctx);

        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, ctx.Response.ContentType, ((MemoryStream)ctx.Response.Body).ToArray());
    }

    private sealed class StubHealthService(SystemHealthReport report) : ISystemHealthService
    {
        public Task<SystemHealthReport> GetReportAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(report);
    }

    private sealed class StubDirectoryAvailability : IDirectoryAvailability
    {
        public DirectoryAvailabilitySnapshot Current { get; } = new(true, true, "/music/source", "/music/dest", DateTime.UtcNow);
        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);
    }
}
