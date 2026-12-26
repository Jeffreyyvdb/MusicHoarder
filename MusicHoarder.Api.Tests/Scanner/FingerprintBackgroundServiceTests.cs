using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Scanner;

/// <summary>
/// A file fpcalc cannot read stays unreadable across API restarts, so its failure is kept on the row
/// and a fresh service (a restart) must not fingerprint it again until the file changes.
/// </summary>
public sealed class FingerprintBackgroundServiceTests : IDisposable
{
    private readonly string _source = Directory.CreateTempSubdirectory("mh-fingerprint").FullName;
    private readonly StubAvailability _availability = new();
    private readonly string _brokenPath;

    public FingerprintBackgroundServiceTests()
    {
        _brokenPath = Path.Combine(_source, "broken.mp3");
        File.WriteAllText(_brokenPath, "not audio");
    }

    public void Dispose() => Directory.Delete(_source, recursive: true);

    [Fact]
    public async Task A_missing_file_is_skipped_for_now_but_not_marked_failed()
    {
        await using var db = CreateDbContext();
        var song = AddSong(db, Path.Combine(_source, "gone.mp3"));
        await db.SaveChangesAsync();

        var fpcalc = new StubFpcalc();
        var service = CreateService(db, fpcalc);
        Assert.Equal(1, await service.ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Null(song.FingerprintError);
        // The run has to end: the same service does not pick the song again right away.
        Assert.Equal(0, await service.ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None));

        fpcalc.Succeed = true;
        await CreateService(db, fpcalc).ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Equal("AQAA", song.Fingerprint);
    }

    [Fact]
    public async Task A_run_stops_when_the_source_goes_offline()
    {
        await using var db = CreateDbContext();
        var song = AddSong(db, _brokenPath);
        await db.SaveChangesAsync();
        _availability.Online = false;

        var fpcalc = new StubFpcalc();
        Assert.Equal(0, await CreateService(db, fpcalc).ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(0, fpcalc.Calls);
        Assert.Null(song.FingerprintError);
    }

    [Fact]
    public async Task Failed_song_is_not_requeued_after_a_restart()
    {
        await using var db = CreateDbContext();
        var song = AddSong(db, _brokenPath);
        await db.SaveChangesAsync();

        var fpcalc = new StubFpcalc();
        Assert.Equal(1, await CreateService(db, fpcalc).ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(1, fpcalc.Calls);
        Assert.StartsWith("exited 3", song.FingerprintError);

        // A new service instance has no memory of the failure: only the row can tell it.
        var restarted = CreateService(db, fpcalc);
        Assert.Equal(0, await restarted.ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(1, fpcalc.Calls);
    }

    [Fact]
    public async Task Changed_file_is_retried_and_a_success_clears_the_failure()
    {
        await using var db = CreateDbContext();
        var song = AddSong(db, _brokenPath);
        await db.SaveChangesAsync();

        var fpcalc = new StubFpcalc();
        await CreateService(db, fpcalc).ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.NotNull(song.FingerprintError);

        // The file was repaired: a re-scan writes its new size and mtime.
        song.FileSizeBytes += 1;
        song.LastModifiedUtc = song.LastModifiedUtc.AddMinutes(5);
        await db.SaveChangesAsync();
        fpcalc.Succeed = true;

        Assert.Equal(1, await CreateService(db, fpcalc).ProcessNextBatchAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(2, fpcalc.Calls);
        Assert.Equal("AQAA", song.Fingerprint);
        Assert.Null(song.FingerprintError);
        Assert.Null(song.FingerprintFailedFileSizeBytes);
        Assert.Null(song.FingerprintFailedLastModifiedUtc);
    }

    [Fact]
    public async Task Fingerprints_committed_before_a_cancel_still_reach_enrichment()
    {
        var cancelAfterSave = new CancelAfterSave();
        await using var db = CreateDbContext(cancelAfterSave);
        var song = AddSong(db, "/source/a.mp3");
        await db.SaveChangesAsync();

        var jobs = new JobManager();
        var enrichment = new EnrichmentPipelineChannel(jobs, new EnrichmentProgressTracker());
        using var run = new CancellationTokenSource();
        // The run is cancelled the moment the batch's fingerprints are committed.
        cancelAfterSave.Run = run;

        await CreateService(db, new StubFpcalc { Succeed = true }, enrichment)
            .ProcessNextBatchAsync(Guid.NewGuid(), run.Token);

        Assert.True(run.IsCancellationRequested);
        Assert.Equal("AQAA", song.Fingerprint);
        // A fingerprinted song is only found again by the startup backfill in auto mode, so the batch
        // that committed it must still hand it to enrichment.
        Assert.Equal(1, enrichment.Waiting);
    }

    private static SongMetadata AddSong(MusicHoarderDbContext db, string path)
    {
        var song = new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = path,
            FileName = Path.GetFileName(path),
            Extension = ".mp3",
            FileSizeBytes = 1000,
            LastModifiedUtc = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc),
            IndexedAtUtc = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc),
        };
        db.Songs.Add(song);
        return song;
    }

    private FingerprintBackgroundService CreateService(
        MusicHoarderDbContext db, IFpcalcService fpcalc, EnrichmentPipelineChannel? enrichment = null)
    {
        var jobManager = new JobManager();
        return new FingerprintBackgroundService(
            new TestScopeFactory(db),
            jobManager,
            new FingerprintProgressTracker(),
            fpcalc,
            null!, // duplicate detection runs after a whole run, not per batch
            enrichment ?? new EnrichmentPipelineChannel(jobManager, new EnrichmentProgressTracker()),
            _availability,
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
            }),
            NullLogger<FingerprintBackgroundService>.Instance);
    }

    private static MusicHoarderDbContext CreateDbContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(interceptors)
            .Options);

    private sealed class StubAvailability : IDirectoryAvailability
    {
        public bool Online { get; set; } = true;
        public DirectoryAvailabilitySnapshot Current => new(Online, true, "/source", "/dest", DateTime.UtcNow);
        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Current);
    }

    /// <summary>Cancels <see cref="Run"/>, once it is set, right after a save commits.</summary>
    private sealed class CancelAfterSave : SaveChangesInterceptor
    {
        public CancellationTokenSource? Run { get; set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            Run?.Cancel();
            return base.SavedChangesAsync(eventData, result, ct);
        }
    }

    private sealed class StubFpcalc : IFpcalcService
    {
        public int Calls { get; private set; }
        public bool Succeed { get; set; }

        public Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Succeed
                ? FpcalcOutcome.Success(new FpcalcResult(200, "AQAA"))
                : FpcalcOutcome.Failure("exited 3: Error reading from the audio source (Invalid data found when processing input)"));
        }
    }

    private sealed class TestScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new TestScope(new TestServiceProvider(db));
    }

    private sealed class TestScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class TestServiceProvider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(MusicHoarderDbContext) ? db : null;
    }
}
