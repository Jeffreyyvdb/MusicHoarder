using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>
/// The pipeline's counters are for admins with a live session. A progress stream that is already
/// open follows a revoked session or a withdrawn admin role within a bounded time, like the
/// playback and chat streams. Runs the real authentication middleware, session store and route.
/// </summary>
public sealed class EnrichmentProgressSessionTests
{
    private const int CountAtConnect = 7654;
    private const int CountAfterwards = 8765;

    /// <summary>The bound the playback and chat streams keep between two session checks.</summary>
    private static readonly TimeSpan RecheckBound = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_progress_stream_stops_sending_counters_when_admin_access_is_withdrawn(bool revokeSession)
    {
        await using var host = await Host.StartAsync();
        var (http, body, run) = host.Open();
        await body.WaitForAsync($":{CountAtConnect}");

        if (revokeSession)
        {
            await host.Auth.RevokeAsync(host.SessionId, allForUser: true, CancellationToken.None);
            var (again, _, denied) = host.Open();
            await denied;
            Assert.Equal(StatusCodes.Status401Unauthorized, again.Response.StatusCode);
        }
        else
        {
            await host.DemoteAsync();
        }

        await Task.WhenAny(run, Task.Delay(RecheckBound + TimeSpan.FromSeconds(3)));
        var ended = run.IsCompleted;
        host.Scan.Start(Guid.NewGuid(), CountAfterwards);
        await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(3)));
        http.Abort();
        await run;

        Assert.DoesNotContain($":{CountAfterwards}", body.Text);
        if (revokeSession)
            Assert.True(ended, "the stream was still open after its session was revoked");
    }

    private sealed class Host : IAsyncDisposable
    {
        private static readonly Guid AdminId = new("5d0c7f2e-3b1a-4c8d-9e6f-1a2b3c4d5e6f");

        private readonly DbContextOptions<MusicHoarderDbContext> _dbOptions =
            new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        private readonly List<CancellationTokenSource> _requests = [];
        private WebApplication _app = null!;
        private RequestDelegate _pipeline = null!;

        public Guid SessionId { get; } = Guid.NewGuid();
        public ScanProgressTracker Scan { get; } = new();
        public IAuthService Auth => _app.Services.GetRequiredService<IAuthService>();

        public static async Task<Host> StartAsync()
        {
            var host = new Host();
            await using (var db = new MusicHoarderDbContext(host._dbOptions))
            {
                db.Users.Add(new User
                {
                    Id = AdminId,
                    Email = "second-admin@example.com",
                    EmailNormalized = User.Normalize("second-admin@example.com"),
                    DisplayName = "Second admin",
                    Role = UserRole.Admin,
                    CreatedAtUtc = DateTime.UtcNow,
                });
                db.Sessions.Add(new Session
                {
                    Id = host.SessionId,
                    UserId = AdminId,
                    IssuedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
                });
                await db.SaveChangesAsync();
            }

            var jobs = new JobManager();
            jobs.TryStartJob(JobType.Scan, out _, out _);
            host.Scan.Start(Guid.NewGuid(), CountAtConnect);

            var authOptions = new FixedOptions<AuthOptions>(new AuthOptions
            {
                OwnerEmail = "owner@example.com",
                DemoUserEmail = "demo@example.com",
                SessionLifetimeDays = 30,
            });
            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<ICurrentUserAccessor, HttpContextCurrentUserAccessor>();
            builder.Services.AddScoped(_ => new MusicHoarderDbContext(host._dbOptions));
            builder.Services.AddSingleton<ISessionCookieService>(
                new SessionCookieService(new EphemeralDataProtectionProvider(), authOptions));
            builder.Services.AddSingleton<IAuthService>(sp => new AuthService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
                sp.GetRequiredService<IHostEnvironment>(),
                authOptions,
                NullLogger<AuthService>.Instance));
            builder.Services.AddSingleton(jobs);
            builder.Services.AddSingleton(host.Scan);
            builder.Services.AddSingleton(new FingerprintProgressTracker());
            builder.Services.AddSingleton(new EnrichmentProgressTracker());
            builder.Services.AddSingleton(new LibraryBuilderProgressTracker());
            builder.Services.AddSingleton(new DownloadProgressTracker());
            host._app = builder.Build();

            // The table holds many handlers with unrelated dependencies; only the progress route runs.
            var routes = new Routes(host._app.Services);
            routes.MapEnrichmentEndpoints();
            var endpoint = routes.DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
                .Single(e => e.RoutePattern.RawText == "/api/enrichment/progress");

            var pipeline = new ApplicationBuilder(host._app.Services);
            pipeline.UseMiddleware<AuthenticationMiddleware>();
            pipeline.UseMiddleware<RequireAuthMiddleware>();
            pipeline.Run(ctx => endpoint.RequestDelegate!(ctx));
            host._pipeline = pipeline.Build();
            return host;
        }

        /// <summary>A GET of the progress stream with the session's cookie, left running.</summary>
        public (Request Http, Body Body, Task Run) Open()
        {
            var aborted = new CancellationTokenSource();
            _requests.Add(aborted);
            var body = new Body();
            var cookies = _app.Services.GetRequiredService<ISessionCookieService>();
            var scope = _app.Services.CreateScope();
            var http = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                RequestAborted = aborted.Token,
            };
            http.Request.Method = HttpMethods.Get;
            http.Request.Path = "/api/enrichment/progress";
            http.Request.Headers.Cookie = $"{cookies.CookieName}={cookies.Protect(SessionId)}";
            http.Response.Body = body;

            var run = Task.Run(async () =>
            {
                using (scope)
                {
                    _app.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
                    try
                    {
                        await _pipeline(http);
                    }
                    catch (OperationCanceledException) when (aborted.IsCancellationRequested)
                    {
                    }
                }
            });
            return (new Request(http.Response, aborted), body, run);
        }

        /// <summary>What FriendsEndpoints.UpdateCapabilities does to an account that loses Administer.</summary>
        public async Task DemoteAsync()
        {
            await using var db = new MusicHoarderDbContext(_dbOptions);
            var user = await db.Users.SingleAsync(u => u.Id == AdminId);
            user.Role = UserRole.Member;
            await db.SaveChangesAsync();
            Auth.InvalidateUser(AdminId);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var request in _requests) await request.CancelAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed record Request(HttpResponse Response, CancellationTokenSource Aborted)
    {
        public void Abort() => Aborted.Cancel();
    }

    /// <summary>A response body the test can read while the stream is still being written.</summary>
    private sealed class Body : MemoryStream
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _text = new();

        public string Text
        {
            get { lock (_gate) return _text.ToString(); }
        }

        public async Task WaitForAsync(string expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!Text.Contains(expected))
            {
                Assert.True(DateTime.UtcNow < deadline, $"never received {expected}; got: {Text}");
                await Task.Delay(20);
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_gate) _text.Append(Encoding.UTF8.GetString(buffer));
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Routes(IServiceProvider inner) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = new Provider(inner);
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => throw new NotSupportedException();
    }

    private sealed class Provider(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProviderIsService) ? new IsService() : inner.GetService(serviceType);
    }

    /// <summary>Treats every application type that is not a request body as a service.</summary>
    private sealed class IsService : IServiceProviderIsService
    {
        bool IServiceProviderIsService.IsService(Type serviceType) =>
            serviceType.IsInterface || (serviceType.IsClass && serviceType != typeof(string) && !serviceType.IsArray
                && !serviceType.Name.EndsWith("Request", StringComparison.Ordinal));
    }

    private sealed class FixedOptions<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
