using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Tests.Library;

/// <summary>
/// A started build runs under the Build step's own cancellation: pausing Build stops it, and pausing
/// another step that happens to be running at the same time (Enrich here) leaves it alone.
/// </summary>
public sealed class LibraryBuilderBackgroundServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Pausing_build_stops_a_started_build_while_enrich_is_running()
    {
        await using var run = await StartBuildBesideEnrichAsync();

        run.Jobs.PauseStep(JobType.Build);

        Assert.True(run.BuildToken.IsCancellationRequested, "the build kept running after Build was paused");
        // A paused step reads "Paused" once its run has ended.
        await WaitForStatusAsync(run.Jobs, JobType.Build, "Paused");
    }

    [Fact]
    public async Task Pausing_enrich_leaves_a_started_build_running()
    {
        await using var run = await StartBuildBesideEnrichAsync();

        run.Jobs.PauseStep(JobType.Enrich);

        Assert.False(run.BuildToken.IsCancellationRequested, "pausing Enrich cancelled the build");
        Assert.Equal("Running", run.Jobs.GetStepSnapshot(JobType.Build).Status);
    }

    [Fact]
    public async Task Changing_the_file_name_format_renames_built_files_without_a_restart()
    {
        await using var run = await StartIdleWorkerAsync(autoStart: true,
            Built("Song", 2, "02 - Song.mp3"));

        run.Settings.TrackFileNameFormat = TrackFileNameFormat.TitleOnly;

        await run.WaitForPathsAsync("Song.mp3");
        Assert.Equal("Completed", run.Jobs.GetStepSnapshot(JobType.Build).Status);
    }

    [Fact]
    public async Task A_later_build_renames_a_file_whose_new_name_has_become_free()
    {
        await using var run = await StartIdleWorkerAsync(autoStart: false,
            Built("Intro", 1, "Intro.mp3"), Built("01 - Intro", null, "01 - Intro.mp3"));
        await run.BuildAsync();
        await run.WaitForPathsAsync("Intro.mp3", "01 - Intro.mp3");

        await using (var scope = run.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            (await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.TrackNumber == null)).DeletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            run.Files.File.Delete($"{Album}/01 - Intro.mp3");
        }
        await run.BuildAsync();

        await run.WaitForPathsAsync("01 - Intro.mp3");
    }

    [Fact]
    public async Task A_run_settles_the_file_names_before_it_builds_anything()
    {
        var cutOff = Built("Intro", 1, "01 - Intro.mp3");
        cutOff.PlanLibraryFileMove($"{Album}/Intro.mp3");
        await using var run = await StartIdleWorkerAsync(autoStart: false, cutOff, Built("Song", 2, "02 - Song.mp3"));
        run.Files.File.Move($"{Album}/01 - Intro.mp3", $"{Album}/Intro.mp3");
        run.Settings.TrackFileNameFormat = TrackFileNameFormat.TitleOnly;

        await run.BuildAsync();

        Assert.Equal([$"{Album}/Intro.mp3", $"{Album}/Song.mp3"], run.Builder.PathsAtFirstBatch);
        await run.WaitForPathsAsync("Intro.mp3", "Song.mp3");
    }

    private const string Album = "/dest/Artist/2026 - Album";

    private static SongMetadata Built(string title, int? track, string file)
    {
        var song = LibraryBuilderServiceTests.CreateMatchedSong($"/source/{file}", 1, title);
        song.TrackNumber = track;
        song.LyricsStatus = LyricsStatus.Fetched;
        song.MarkBuildDone($"{Album}/{file}");
        return song;
    }

    private static async Task<IdleWorker> StartIdleWorkerAsync(bool autoStart, params SongMetadata[] built)
    {
        var settings = new Download.FakeRuntimeSettings();
        var options = Options();
        options.Value.AutoStartPipeline = autoStart;
        options.Value.LibraryBuilderIdleDelaySeconds = 1;
        var files = new MockFileSystem();
        var database = Guid.NewGuid().ToString("N");
        var builder = new EmptyBuilder();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILibraryBuilderService>(builder)
            .AddSingleton<IRuntimeSettingsService>(settings)
            .AddSingleton(options)
            .AddSingleton<IFileSystem>(files)
            .AddSingleton<IDestinationPathResolver, DestinationPathResolver>()
            .AddScoped<TrackFileRenamer>()
            .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.Songs.AddRange(built);
            await db.SaveChangesAsync();
        }
        foreach (var song in built)
            files.AddFile(song.DestinationPath!, new MockFileData(song.Title!));
        builder.Services = services;

        var jobs = new JobManager();
        var worker = new LibraryBuilderBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(), jobs, new LibraryBuilderProgressTracker(),
            new FakeDirectoryAvailability("/source", "/dest"), options, NullLogger<LibraryBuilderBackgroundService>.Instance);
        await worker.StartAsync(default);
        return new IdleWorker(jobs, worker, services, settings, files, builder);
    }

    private sealed record IdleWorker(
        JobManager Jobs, LibraryBuilderBackgroundService Worker, ServiceProvider Services,
        Download.FakeRuntimeSettings Settings, MockFileSystem Files, EmptyBuilder Builder) : IAsyncDisposable
    {
        public async Task BuildAsync()
        {
            Assert.True(Jobs.TryStartJob(JobType.Build, out _, out _));
            await WaitForStatusAsync(Jobs, JobType.Build, "Completed");
        }

        public async Task WaitForPathsAsync(params string[] names)
        {
            var expected = names.Select(n => $"{Album}/{n}").Order(StringComparer.Ordinal).ToList();
            var deadline = DateTime.UtcNow + Patience;
            while (true)
            {
                await using var scope = Services.CreateAsyncScope();
                var paths = (await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().Songs.IgnoreQueryFilters()
                    .Where(s => s.DeletedAtUtc == null).Select(s => s.DestinationPath!).ToListAsync()).Order(StringComparer.Ordinal).ToList();
                if (paths.SequenceEqual(expected) && Jobs.GetStepSnapshot(JobType.Build).Status != "Running")
                {
                    Assert.All(paths, p => Assert.True(Files.File.Exists(p)));
                    return;
                }
                if (DateTime.UtcNow > deadline)
                    Assert.Equal(expected, paths);
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Worker.StopAsync(default);
            Worker.Dispose();
            await Services.DisposeAsync();
        }
    }

    private static async Task WaitForStatusAsync(JobManager jobs, JobType step, string status)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (jobs.GetStepSnapshot(step).Status != status)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"{step} stayed {jobs.GetStepSnapshot(step).Status}, expected {status}");
            await Task.Delay(10);
        }
    }

    private static async Task<BuildRun> StartBuildBesideEnrichAsync()
    {
        var jobs = new JobManager();
        // Enrich comes before Build in the step order, so a worker that takes "the first running
        // step's token" instead of its own picks up Enrich's.
        Assert.True(jobs.TryStartJob(JobType.Enrich, out _, out _));
        Assert.True(jobs.TryStartJob(JobType.Build, out _, out _));

        var builder = new BlockingBuilder();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILibraryBuilderService>(builder)
            .AddSingleton<IRuntimeSettingsService>(new Download.FakeRuntimeSettings())
            .AddSingleton(Options())
            .AddSingleton<IFileSystem>(new MockFileSystem())
            .AddSingleton<IDestinationPathResolver, DestinationPathResolver>()
            .AddScoped<TrackFileRenamer>()
            .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")))
            .BuildServiceProvider();
        var worker = new LibraryBuilderBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(),
            jobs,
            new LibraryBuilderProgressTracker(),
            new FakeDirectoryAvailability("/source", "/dest"),
            Options(),
            NullLogger<LibraryBuilderBackgroundService>.Instance);

        var run = new BuildRun(jobs, worker, services, default);
        await worker.StartAsync(default);
        try
        {
            return run with { BuildToken = await builder.Started.Task.WaitAsync(Patience) };
        }
        catch
        {
            await run.DisposeAsync();
            throw;
        }
    }

    private static Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            AutoStartPipeline = false,
            EnableAlbumIdentityReconciliation = false,
            EnableAlbumSplitSelfHeal = false,
            EnableArtistCreditSelfHeal = false,
            EnableArtistCreditRepairSelfHeal = false,
            LibraryBuilderIdleDelaySeconds = 3600,
        });

    private sealed class EmptyBuilder : ILibraryBuilderService
    {
        public IServiceProvider? Services { get; set; }

        /// <summary>The songs' paths when the first batch started.</summary>
        public List<string?>? PathsAtFirstBatch { get; private set; }

        public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
        {
            using var scope = Services!.CreateScope();
            PathsAtFirstBatch ??= await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().Songs.IgnoreQueryFilters()
                .Select(s => s.DestinationPath).Order().ToListAsync(ct);
            return new LibraryBuildBatchResult(0, 0, 0, TimeSpan.Zero);
        }
    }

    private sealed record BuildRun(
        JobManager Jobs,
        LibraryBuilderBackgroundService Worker,
        ServiceProvider Services,
        CancellationToken BuildToken) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Release a still-running build through its step too, so teardown cannot hang even if the
            // worker hands the builder the bare step token instead of one linked to its stopping token.
            Jobs.Cancel();
            await Worker.StopAsync(default);
            Worker.Dispose();
            await Services.DisposeAsync();
        }
    }

    /// <summary>Hands its first batch's token to the test and holds the batch until that token is cancelled.</summary>
    private sealed class BlockingBuilder : ILibraryBuilderService
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
        {
            Started.TrySetResult(ct);
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return new LibraryBuildBatchResult(0, 0, 0, TimeSpan.Zero);
        }
    }
}
