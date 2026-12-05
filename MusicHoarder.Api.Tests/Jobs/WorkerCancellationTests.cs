using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Download;

namespace MusicHoarder.Api.Tests.Jobs;

/// <summary>
/// Cancelling a step (the cancel endpoint, or pausing it) while one of its batches is in flight ends
/// the step Cancelled. The batch throws <see cref="OperationCanceledException"/> from wherever it was
/// waiting; that is the user's cancel, not a failure of the run.
/// </summary>
public sealed class WorkerCancellationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fingerprint_run_cancelled_mid_batch_ends_cancelled(bool pause)
    {
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection()
            .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName))
            .BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.Songs.Add(new SongMetadata
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SourcePath = "/source/a.mp3",
                FileName = "a.mp3",
                Extension = ".mp3",
                FileSizeBytes = 1000,
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var jobs = new JobManager();
        var fpcalc = new BlockingFpcalc();
        var worker = new FingerprintBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            jobs,
            new FingerprintProgressTracker(),
            fpcalc,
            null!, // duplicate detection only runs after a run that was not cancelled
            new EnrichmentPipelineChannel(jobs, new EnrichmentProgressTracker()),
            new OnlineDirectories(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
                AutoStartPipeline = false,
                FingerprintIdleDelaySeconds = 3600,
            }),
            NullLogger<FingerprintBackgroundService>.Instance);

        await AssertCancelledMidBatchAsync(worker, jobs, JobType.Fingerprint, fpcalc.Entered, pause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Library_build_cancelled_mid_batch_ends_cancelled(bool pause)
    {
        var builder = new BlockingLibraryBuilder();
        var services = new ServiceCollection()
            .AddSingleton<ILibraryBuilderService>(builder)
            .BuildServiceProvider();
        var jobs = new JobManager();
        var worker = new LibraryBuilderBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            jobs,
            new LibraryBuilderProgressTracker(),
            new OnlineDirectories(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = "/dest",
                AutoStartPipeline = false,
                LibraryBuilderIdleDelaySeconds = 3600,
                EnableAlbumSplitSelfHeal = false,
                EnableArtistCreditSelfHeal = false,
                EnableArtistCreditRepairSelfHeal = false,
            }),
            NullLogger<LibraryBuilderBackgroundService>.Instance);

        await AssertCancelledMidBatchAsync(worker, jobs, JobType.Build, builder.Entered, pause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_run_cancelled_mid_batch_ends_cancelled(bool pause)
    {
        var downloadDir = Path.Combine(Path.GetTempPath(), $"mh-cancel-{Guid.NewGuid():N}");
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            DownloadDirectory = downloadDir,
            EnableWishlistDownloads = true,
            DownloadIdleDelaySeconds = 3600,
        });
        var provider = new BlockingDownloadProvider();
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection()
            .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddScoped(_ => new WishlistDownloadProcessor(
                [provider],
                new DownloadProgressTracker(),
                new FakeMusicVideoDownloader(),
                new MusicVideoChannel(),
                new FakeDownloadArtworkEmbedder(),
                new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
                TestDownloadedSongRows.Create(),
                options,
                NullLogger<WishlistDownloadProcessor>.Instance))
            .BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SpotifyTrackId = "track-1",
                Title = "Title",
                Artist = "Artist",
                Album = "Album",
                DurationMs = 200_000,
                Status = WishlistItemStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var jobs = new JobManager();
        var worker = new DownloadBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            jobs,
            new DownloadProgressTracker(),
            new TestOwnerLookupService(),
            options,
            new FakeRuntimeSettings(),
            NullLogger<DownloadBackgroundService>.Instance);

        try
        {
            await AssertCancelledMidBatchAsync(worker, jobs, JobType.Download, provider.Entered, pause);
        }
        finally
        {
            try { Directory.Delete(downloadDir, recursive: true); } catch (IOException) { /* best effort */ }
        }
    }

    /// <summary>
    /// Starts <paramref name="jobType"/>, waits until the worker is inside a batch (<paramref name="inBatch"/>),
    /// cancels the step the way the cancel endpoint or a pause does, and asserts it ends Cancelled.
    /// </summary>
    private static async Task AssertCancelledMidBatchAsync(
        Microsoft.Extensions.Hosting.BackgroundService worker, JobManager jobs, JobType jobType, Task inBatch, bool pause)
    {
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(jobs.TryStartJob(jobType, out _, out _));
            await inBatch.WaitAsync(Patience);

            if (pause)
                jobs.PauseStep(jobType);
            else
                Assert.True(jobs.Cancel());

            var deadline = DateTime.UtcNow + Patience;
            while (jobs.GetStepSnapshot(jobType).Status == "Running" && DateTime.UtcNow < deadline)
                await Task.Delay(10);

            // A paused step reads "Paused" once it stops running; that label hides whether it ended
            // Cancelled or Failed, so lift the pause to read the run's own outcome.
            if (pause)
                jobs.ResumeStep(jobType);
            Assert.Equal("Cancelled", jobs.GetStepSnapshot(jobType).Status);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class OnlineDirectories : IDirectoryAvailability
    {
        public DirectoryAvailabilitySnapshot Current { get; } = new(
            SourceAvailable: true,
            DestinationAvailable: true,
            SourceDirectory: "/source",
            DestinationDirectory: "/dest",
            CheckedAtUtc: DateTime.UtcNow);

        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Current);
    }

    /// <summary>An fpcalc call that only ends when it is cancelled.</summary>
    private sealed class BlockingFpcalc : IFpcalcService
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;

        public async Task<FpcalcOutcome> GetFingerprintAsync(string filePath, int? maxLengthSeconds = null, CancellationToken ct = default)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>A build batch that only ends when it is cancelled.</summary>
    private sealed class BlockingLibraryBuilder : ILibraryBuilderService
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;

        public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>A download that only ends when it is cancelled.</summary>
    private sealed class BlockingDownloadProvider : IDownloadProvider
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;
        public string Name => "blocking";

        public async Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }
}
