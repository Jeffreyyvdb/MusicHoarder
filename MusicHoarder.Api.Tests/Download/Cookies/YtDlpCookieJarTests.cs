using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Download.Cookies;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Download.Cookies;

public sealed class YtDlpCookieJarTests : IDisposable
{
    private const string SignedIn =
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSID\tfake-sid\n" +
        ".youtube.com\tTRUE\t/\tTRUE\t1893456000\tSAPISID\tfake-sapisid\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("mh-jar-").FullName;
    private readonly MusicHoarderDbContext _db = new(
        new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Acquire_IsNullWhenNothingIsConfiguredOrUploaded()
    {
        Assert.Null(await CreateJar().AcquireAsync(CancellationToken.None));
        Assert.Null(await CreateJar(filePath: Path.Combine(_dir, "missing.txt")).AcquireAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Acquire_UsesTheConfiguredFileWhenNothingIsUploaded_AndNeverWritesItBack()
    {
        var file = WriteFile(SignedIn);
        var jar = CreateJar(file);

        var lease = await jar.AcquireAsync(CancellationToken.None);
        Assert.NotNull(lease);
        Assert.NotEqual(file, lease.Path);
        File.WriteAllText(lease.Path, "# Netscape HTTP Cookie File\n" + SignedIn.Replace("fake-sid", "rotated-sid"));
        await lease.DisposeAsync();

        Assert.Equal(SignedIn, File.ReadAllText(file));
        Assert.Equal(CookieSource.File, (await jar.GetSnapshotAsync(CancellationToken.None)).Source);
        Assert.Empty(await _db.YouTubeCookieJars.ToListAsync());
    }

    [Fact]
    public async Task Acquire_PrefersTheUploadedCookiesOverTheFile()
    {
        var jar = CreateJar(WriteFile(".youtube.com\tTRUE\t/\tTRUE\t0\tSID\tfrom-file\n"));
        await jar.SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);

        await using var lease = await jar.AcquireAsync(CancellationToken.None);

        Assert.NotNull(lease);
        Assert.Contains("fake-sid", File.ReadAllText(lease.Path));
        Assert.Equal(CookieSource.Uploaded, (await jar.GetSnapshotAsync(CancellationToken.None)).Source);
    }

    [Fact]
    public async Task Dispose_DeletesTheTempCopy()
    {
        var jar = CreateJar();
        await jar.SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);

        var lease = await jar.AcquireAsync(CancellationToken.None);
        var path = lease!.Path;
        Assert.True(File.Exists(path));
        await lease.DisposeAsync();

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Dispose_StoresCookiesYtDlpRefreshed()
    {
        var jar = CreateJar();
        await jar.SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);

        var lease = await jar.AcquireAsync(CancellationToken.None);
        File.WriteAllText(lease!.Path, "# Netscape HTTP Cookie File\n" + SignedIn.Replace("fake-sid", "rotated-sid"));
        await lease.DisposeAsync();

        var snapshot = await jar.GetSnapshotAsync(CancellationToken.None);
        Assert.Contains(snapshot.Cookies, c => c.Name == "SID" && c.Value == "rotated-sid");
        Assert.NotNull(snapshot.RefreshedAtUtc);
        var row = await _db.YouTubeCookieJars.AsNoTracking().SingleAsync();
        Assert.Contains("rotated-sid", row.Content);
    }

    [Fact]
    public async Task Dispose_DoesNotWriteWhenNothingChanged()
    {
        var jar = CreateJar();
        await jar.SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);

        var lease = await jar.AcquireAsync(CancellationToken.None);
        await lease!.DisposeAsync();

        Assert.Null((await jar.GetSnapshotAsync(CancellationToken.None)).RefreshedAtUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData(".youtube.com\tTRUE\t/\tTRUE\t0\tVISITOR_INFO1_LIVE\tsigned-out\n")]
    public async Task Dispose_KeepsTheStoredCookiesWhenTheRewrittenFileHasNoSignIn(string rewritten)
    {
        var jar = CreateJar();
        await jar.SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);

        var lease = await jar.AcquireAsync(CancellationToken.None);
        File.WriteAllText(lease!.Path, rewritten);
        await lease.DisposeAsync();

        var snapshot = await jar.GetSnapshotAsync(CancellationToken.None);
        Assert.Contains(snapshot.Cookies, c => c.Name == "SID" && c.Value == "fake-sid");
        Assert.Null(snapshot.RefreshedAtUtc);
    }

    [Fact]
    public async Task Dispose_DoesNotOverwriteAnUploadMadeAfterTheLeaseWasTaken()
    {
        var jar = CreateJar();
        await jar.SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);
        var lease = await jar.AcquireAsync(CancellationToken.None);

        await jar.SaveUploadedAsync(Parse(SignedIn.Replace("fake-sid", "fresh-upload")), CancellationToken.None);
        File.WriteAllText(lease!.Path, "# Netscape HTTP Cookie File\n" + SignedIn.Replace("fake-sid", "stale-refresh"));
        await lease.DisposeAsync();

        var snapshot = await jar.GetSnapshotAsync(CancellationToken.None);
        Assert.Contains(snapshot.Cookies, c => c.Value == "fresh-upload");
        Assert.DoesNotContain(snapshot.Cookies, c => c.Value == "stale-refresh");
    }

    [Fact]
    public async Task DeleteUploaded_FallsBackToTheFile()
    {
        var jar = CreateJar(WriteFile(SignedIn));
        await jar.SaveUploadedAsync(Parse(SignedIn.Replace("fake-sid", "uploaded")), CancellationToken.None);

        Assert.True(await jar.DeleteUploadedAsync(CancellationToken.None));
        Assert.False(await jar.DeleteUploadedAsync(CancellationToken.None));

        var snapshot = await jar.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(CookieSource.File, snapshot.Source);
        Assert.Contains(snapshot.Cookies, c => c.Value == "fake-sid");
    }

    [Fact]
    public async Task ASecondJarOverTheSameDatabase_ReadsWhatWasSaved()
    {
        await CreateJar().SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);

        var snapshot = await CreateJar().GetSnapshotAsync(CancellationToken.None);

        Assert.Equal(CookieSource.Uploaded, snapshot.Source);
        Assert.Equal(2, snapshot.Cookies.Count);
    }

    /// <summary>
    /// The jar's table holds one row, but EF's relational translator still warns that an unfiltered
    /// First() may pick any row, once per query shape on every API start. Only a relational provider
    /// raises it, hence Postgres.
    /// </summary>
    [PostgresFact]
    public async Task ReadsAndWritesTheRowWithoutEfsFirstWithoutOrderByWarning()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var log = new EventLog();
        await using var db = database.NewContext(log);

        await CreateJar(db: db).SaveUploadedAsync(Parse(SignedIn), CancellationToken.None);
        db.ChangeTracker.Clear();
        var jar = CreateJar(db: db);
        var lease = await jar.AcquireAsync(CancellationToken.None);
        File.WriteAllText(lease!.Path, "# Netscape HTTP Cookie File\n" + SignedIn.Replace("fake-sid", "rotated-sid"));
        await lease.DisposeAsync();
        Assert.Contains("rotated-sid", (await db.YouTubeCookieJars.AsNoTracking().SingleAsync()).Content);
        Assert.True(await jar.DeleteUploadedAsync(CancellationToken.None));

        Assert.DoesNotContain(CoreEventId.FirstWithoutOrderByAndFilterWarning, log.EventIds);
    }

    private sealed class EventLog : ILogger
    {
        public List<EventId> EventIds { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => EventIds.Add(eventId);
    }

    private YtDlpCookieJar CreateJar(string? filePath = null, MusicHoarderDbContext? db = null) =>
        new(new SimpleScopeFactory(db ?? _db),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dst",
                YtDlpCookiesPath = filePath ?? string.Empty,
            }),
            NullLogger<YtDlpCookieJar>.Instance);

    private string WriteFile(string content)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content);
        return path;
    }

    private static IReadOnlyList<YtCookie> Parse(string text) => NetscapeCookies.Parse(text).Cookies;

    private sealed class SimpleScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new Provider(db));

        private sealed class Scope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;
            public void Dispose() { }
        }

        private sealed class Provider(MusicHoarderDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) => serviceType == typeof(MusicHoarderDbContext) ? db : null;
        }
    }
}
