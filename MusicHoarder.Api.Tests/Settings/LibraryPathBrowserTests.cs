using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Settings;
using MusicHoarder.Api.Settings.Instance;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Settings;

public sealed class LibraryPathBrowserTests : IDisposable
{
    private static readonly CurrentUser NonAdminMember = new(
        Guid.Parse("00000000-0000-0000-0000-000000000077"),
        "member@local",
        UserRole.Member,
        "Member");

    private readonly string _root;
    private readonly string _source;
    private readonly string _dest;
    private readonly string _downloads;
    private readonly string _outside;

    public LibraryPathBrowserTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mh-paths-test-{Guid.NewGuid():N}");
        _source = Path.Combine(_root, "source");
        _dest = Path.Combine(_root, "destination");
        _downloads = Path.Combine(_root, "downloads");
        _outside = Path.Combine(Path.GetTempPath(), $"mh-paths-outside-{Guid.NewGuid():N}");

        Directory.CreateDirectory(Path.Combine(_source, "AlbumA"));
        Directory.CreateDirectory(Path.Combine(_source, ".hidden-dir"));
        Directory.CreateDirectory(_dest);
        Directory.CreateDirectory(_downloads);
        Directory.CreateDirectory(_outside);

        File.WriteAllText(Path.Combine(_source, "AlbumA", "01.flac"), "fake");
        File.WriteAllText(Path.Combine(_source, "AlbumA", "02.mp3"), "fake");
        File.WriteAllText(Path.Combine(_source, "AlbumA", "cover.jpg"), "fake");
        File.WriteAllText(Path.Combine(_source, "notes.txt"), "fake");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_outside, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Browse_lists_visible_subdirectories_and_breadcrumbs()
    {
        var browser = CreateBrowser(new MusicEnricherOptions
        {
            SourceDirectory = _source,
            DestinationDirectory = _dest,
            DownloadDirectory = _downloads,
            AllowedPathRoots = [_root],
        });

        var result = browser.Browse(_source);

        Assert.Null(result.Error);
        Assert.NotNull(result.Response);
        Assert.Equal(_source, result.Response.CurrentPath);
        Assert.Equal(_root, result.Response.ParentPath);
        Assert.Contains(result.Response.Entries, d => d.Name == "AlbumA" && d.Path == Path.Combine(_source, "AlbumA"));
        Assert.DoesNotContain(result.Response.Entries, d => d.Name == ".hidden-dir");
        Assert.NotEmpty(result.Response.Breadcrumbs);
    }

    [Fact]
    public void Browse_rejects_traversal_and_paths_outside_allowed_roots()
    {
        var browser = CreateBrowser(new MusicEnricherOptions
        {
            SourceDirectory = _source,
            DestinationDirectory = _dest,
            AllowedPathRoots = [_root],
        });

        var traversal = browser.Browse($"{_source}/../outside");
        Assert.Null(traversal.Response);
        Assert.NotNull(traversal.Error);

        var outside = browser.Browse(_outside);
        Assert.Null(outside.Response);
        Assert.NotNull(outside.Error);
    }

    [Fact]
    public void Browse_rejects_symlink_escaping_allowed_root()
    {
        var escapeLink = Path.Combine(_source, "escape-link");
        Directory.CreateSymbolicLink(escapeLink, _outside);

        var browser = CreateBrowser(new MusicEnricherOptions
        {
            SourceDirectory = _source,
            DestinationDirectory = _dest,
            AllowedPathRoots = [_root],
        });

        // Listing _source should not expose the escaping symlink, and browsing it directly must fail.
        var listing = browser.Browse(_source);
        Assert.Null(listing.Error);
        Assert.DoesNotContain(listing.Response!.Entries, d => d.Name == "escape-link");

        var direct = browser.Browse(escapeLink);
        Assert.Null(direct.Response);
        Assert.NotNull(direct.Error);
    }

    [Fact]
    public async Task Preflight_reports_health_audio_count_overlap_and_active_job()
    {
        var jobs = new JobManager();
        var browser = CreateBrowser(new MusicEnricherOptions
        {
            SourceDirectory = _source,
            DestinationDirectory = _dest,
            DownloadDirectory = _downloads,
            AllowedPathRoots = [_root],
        }, jobs);

        var clean = await browser.PreflightAsync(
            new LibraryPathsPreflightRequest(_source, _dest, _downloads),
            CancellationToken.None);

        Assert.Null(clean.OverlapError);
        Assert.False(clean.ActiveJobs.AnyBlocking);
        Assert.True(clean.Source.Exists);
        Assert.True(clean.Source.Readable);
        Assert.Equal(2, clean.Source.SampleAudioCount);
        Assert.True(clean.Destination.Exists);
        Assert.True(clean.Destination.Writable);
        Assert.True(clean.Download.Exists);
        Assert.True(clean.Download.Writable);

        // Nested destination inside source triggers overlap error.
        var nestedDest = Path.Combine(_source, "nested-dest");
        Directory.CreateDirectory(nestedDest);
        var overlap = await browser.PreflightAsync(
            new LibraryPathsPreflightRequest(_source, nestedDest, _downloads),
            CancellationToken.None);

        Assert.NotNull(overlap.OverlapError);

        // Active scan job flags ActiveJobs.ScanRunning.
        Assert.True(jobs.TryStartJob(JobType.Scan, out var jobId, out _));
        try
        {
            var blocked = await browser.PreflightAsync(
                new LibraryPathsPreflightRequest(_source, _dest, _downloads),
                CancellationToken.None);

            Assert.True(blocked.ActiveJobs.AnyBlocking);
            Assert.True(blocked.ActiveJobs.ScanRunning);
            Assert.False(blocked.ActiveJobs.BuildRunning);
        }
        finally
        {
            jobs.SignalComplete(JobType.Scan, jobId);
        }
    }

    [Fact]
    public async Task Browse_and_preflight_endpoints_require_admin()
    {
        await using var harness = await StartAppAsync(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = _source,
            ["MusicEnricher:DestinationDirectory"] = _dest,
            ["MusicEnricher:DownloadDirectory"] = _downloads,
            ["MusicEnricher:AllowedPathRoots:0"] = _root,
        });

        var memberBrowse = await harness.Call(NonAdminMember, "/api/settings/paths/browse", "GET", query: $"?path={Uri.EscapeDataString(_source)}");
        Assert.Equal(StatusCodes.Status403Forbidden, memberBrowse.Status);

        var demoPreflight = await harness.Call(
            TestCurrentUserAccessor.DemoUser,
            "/api/settings/paths/preflight",
            "POST",
            json: JsonSerializer.Serialize(new { sourceDirectory = _source, destinationDirectory = _dest }));
        Assert.Equal(StatusCodes.Status403Forbidden, demoPreflight.Status);

        var adminBrowse = await harness.Call(TestCurrentUserAccessor.OwnerUser, "/api/settings/paths/browse", "GET", query: $"?path={Uri.EscapeDataString(_source)}");
        Assert.Equal(StatusCodes.Status200OK, adminBrowse.Status);
        using var browseDoc = JsonDocument.Parse(adminBrowse.Body);
        Assert.Equal(_source, browseDoc.RootElement.GetProperty("currentPath").GetString());

        var adminPreflight = await harness.Call(
            TestCurrentUserAccessor.OwnerUser,
            "/api/settings/paths/preflight",
            "POST",
            json: JsonSerializer.Serialize(new { sourceDirectory = _source, destinationDirectory = _dest, downloadDirectory = _downloads }));
        Assert.Equal(StatusCodes.Status200OK, adminPreflight.Status);
        using var preflightDoc = JsonDocument.Parse(adminPreflight.Body);
        Assert.Equal(2, preflightDoc.RootElement.GetProperty("source").GetProperty("sampleAudioCount").GetInt32());
    }

    [Fact]
    public async Task Saving_unpinned_paths_reloads_options_and_triggers_directory_probe()
    {
        await using var harness = await StartAppAsync(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/music/source",
            ["MusicEnricher:DestinationDirectory"] = "/music/destination",
            ["MusicEnricher:DownloadDirectory"] = "/data/downloads",
        });

        var payload = JsonSerializer.Serialize(new
        {
            values = new Dictionary<string, string?>
            {
                ["MusicEnricher:SourceDirectory"] = _source,
                ["MusicEnricher:DestinationDirectory"] = _dest,
                ["MusicEnricher:DownloadDirectory"] = _downloads,
            },
        });

        var (status, body) = await harness.Call(TestCurrentUserAccessor.OwnerUser, "/api/settings/instance", "PUT", json: payload);

        Assert.Equal(StatusCodes.Status200OK, status);
        var opts = harness.App.Services.GetRequiredService<IOptionsMonitor<MusicEnricherOptions>>().CurrentValue;
        Assert.Equal(_source, opts.SourceDirectory);
        Assert.Equal(_dest, opts.DestinationDirectory);
        Assert.Equal(_downloads, opts.DownloadDirectory);
        Assert.True(harness.Availability.ProbeCalls >= 1);

        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("pathHealth", out var health));
        Assert.True(health.GetProperty("sourceAvailable").GetBoolean());
        Assert.True(health.GetProperty("destinationAvailable").GetBoolean());
    }

    [Fact]
    public async Task Saving_paths_rejects_pinned_env_override_overlap_and_active_scan_or_build_job()
    {
        await using var harness = await StartAppAsync(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = _source,
            ["MusicEnricher:DestinationDirectory"] = "/music/destination",
            ["MusicEnricher:DownloadDirectory"] = "/data/downloads",
        });

        // 1. Pinned SourceDirectory (non-default env value) cannot be edited.
        var pinnedEdit = JsonSerializer.Serialize(new
        {
            values = new Dictionary<string, string?> { ["MusicEnricher:SourceDirectory"] = _outside },
        });
        var pinnedRes = await harness.Call(TestCurrentUserAccessor.OwnerUser, "/api/settings/instance", "PUT", json: pinnedEdit);
        Assert.Equal(StatusCodes.Status400BadRequest, pinnedRes.Status);

        // 2. Overlapping DestinationDirectory inside SourceDirectory is rejected with 400.
        var nestedDest = Path.Combine(_source, "inside-source");
        Directory.CreateDirectory(nestedDest);
        var overlapEdit = JsonSerializer.Serialize(new
        {
            values = new Dictionary<string, string?> { ["MusicEnricher:DestinationDirectory"] = nestedDest },
        });
        var overlapRes = await harness.Call(TestCurrentUserAccessor.OwnerUser, "/api/settings/instance", "PUT", json: overlapEdit);
        Assert.Equal(StatusCodes.Status400BadRequest, overlapRes.Status);

        // 3. Active Scan job returns 409 Conflict for path edits, while non-path edits still succeed.
        Assert.True(harness.Jobs.TryStartJob(JobType.Scan, out var jobId, out _));
        try
        {
            var pathEdit = JsonSerializer.Serialize(new
            {
                values = new Dictionary<string, string?> { ["MusicEnricher:DestinationDirectory"] = _dest },
            });
            var conflictRes = await harness.Call(TestCurrentUserAccessor.OwnerUser, "/api/settings/instance", "PUT", json: pathEdit);
            Assert.Equal(StatusCodes.Status409Conflict, conflictRes.Status);

            var nonPathEdit = JsonSerializer.Serialize(new
            {
                values = new Dictionary<string, string?> { ["LastFm:ApiKey"] = "test-lastfm-key" },
            });
            var okRes = await harness.Call(TestCurrentUserAccessor.OwnerUser, "/api/settings/instance", "PUT", json: nonPathEdit);
            Assert.Equal(StatusCodes.Status200OK, okRes.Status);
        }
        finally
        {
            harness.Jobs.SignalComplete(JobType.Scan, jobId);
        }
    }

    private static LibraryPathBrowser CreateBrowser(MusicEnricherOptions options, JobManager? jobs = null) =>
        new(new MutableOptionsMonitor<MusicEnricherOptions>(options), jobs ?? new JobManager());

    private static async Task<AppHarness> StartAppAsync(Dictionary<string, string?> environment)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(environment);
        builder.Configuration.AddInstanceSettings();
        builder.Services.AddLogging();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<IServer, NoServer>();
        var database = Guid.NewGuid().ToString("N");
        builder.Services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddMusicHoarderOptions();
        builder.Services.AddInstanceSettingsServices();
        var jobs = new JobManager();
        var availability = new CountingDirectoryAvailability();
        builder.Services.AddSingleton(jobs);
        builder.Services.AddSingleton<IDirectoryAvailability>(availability);
        builder.Services.AddSingleton<LibraryPathBrowser>();

        var app = builder.Build();
        app.MapInstanceSettingsEndpoints();
        app.MapLibraryPathsEndpoints();
        await app.Services.GetRequiredService<InstanceSettingsStore>().LoadAsync();

        return new AppHarness(app, jobs, availability);
    }

    private sealed class AppHarness(WebApplication app, JobManager jobs, CountingDirectoryAvailability availability) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;
        public JobManager Jobs { get; } = jobs;
        public CountingDirectoryAvailability Availability { get; } = availability;

        public async Task<(int Status, string Body)> Call(CurrentUser? caller, string route, string method, string? json = null, string? query = null)
        {
            var endpoint = ((IEndpointRouteBuilder)App).DataSources
                .SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>()
                .Single(e => e.RoutePattern.RawText!.TrimEnd('/') == route
                    && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));

            var http = new DefaultHttpContext { RequestServices = new WithCaller(App.Services, new TestCurrentUserAccessor(caller)) };
            http.Request.Method = method;
            if (!string.IsNullOrEmpty(query))
                http.Request.QueryString = new QueryString(query);
            http.Response.Body = new MemoryStream();
            if (json is not null)
            {
                http.Request.ContentType = "application/json";
                var bytes = Encoding.UTF8.GetBytes(json);
                http.Request.Body = new MemoryStream(bytes);
                http.Request.ContentLength = bytes.Length;
                http.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            }

            http.SetEndpoint(endpoint);
            await endpoint.RequestDelegate!(http);
            return (http.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()));
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private sealed class CountingDirectoryAvailability : IDirectoryAvailability
    {
        public int ProbeCalls { get; private set; }
        public DirectoryAvailabilitySnapshot Current => new(true, true, "/music/source", "/music/destination", DateTime.UtcNow);

        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default)
        {
            ProbeCalls++;
            return Task.FromResult(Current);
        }
    }

    private sealed class WithCaller(IServiceProvider inner, ICurrentUserAccessor accessor) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ICurrentUserAccessor) ? accessor : inner.GetService(serviceType);
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }
}
