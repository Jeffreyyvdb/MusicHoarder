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
        var settings = new Download.FakeRuntimeSettings();
        var options = Options();
        var database = Guid.NewGuid().ToString("N");
        await using var services = new ServiceCollection()
            .AddSingleton<ILibraryBuilderService>(new EmptyBuilder())
            .AddSingleton<IRuntimeSettingsService>(settings)
            .AddSingleton(options)
            .AddSingleton<IDestinationPathResolver, DestinationPathResolver>()
            .AddScoped<TrackFileRenameSweep>()
            .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var song = LibraryBuilderServiceTests.CreateMatchedSong("/source/a.mp3", 1, "Song", trackNumber: 2);
            song.MarkBuildDone("/dest/Artist/2026 - Album/02 - Song.mp3");
            db.Songs.Add(song);
            await db.SaveChangesAsync();
        }
        var jobs = new JobManager();
        using var worker = new LibraryBuilderBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(), jobs, new LibraryBuilderProgressTracker(),
            new FakeDirectoryAvailability("/source", "/dest"), options, NullLogger<LibraryBuilderBackgroundService>.Instance);
        await worker.StartAsync(default);

        await BuildAsync();
        Assert.Null(await QueuedPathAsync());

        settings.TrackFileNameFormat = TrackFileNameFormat.TitleOnly;
        await BuildAsync();
        Assert.Equal("/dest/Artist/2026 - Album/02 - Song.mp3", await QueuedPathAsync());

        await worker.StopAsync(default);

        async Task BuildAsync()
        {
            Assert.True(jobs.TryStartJob(JobType.Build, out _, out _));
            await WaitForStatusAsync(jobs, JobType.Build, "Completed");
        }

        async Task<string?> QueuedPathAsync()
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().Songs
                .IgnoreQueryFilters().Select(s => s.PreviousDestinationPath).SingleAsync();
        }
    }

    [Fact]
    public async Task One_run_renames_a_file_whose_new_name_was_taken_when_it_started()
    {
        var options = Options();
        var database = Guid.NewGuid().ToString("N");
        const string Album = "/dest/Artist/2026 - Album";
        var builder = new RenamingBuilder();
        await using var services = new ServiceCollection()
            .AddSingleton<ILibraryBuilderService>(builder)
            .AddSingleton<IRuntimeSettingsService>(new Download.FakeRuntimeSettings())
            .AddSingleton(options)
            .AddSingleton<IDestinationPathResolver, DestinationPathResolver>()
            .AddScoped<TrackFileRenameSweep>()
            .AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        builder.Services = services;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var waits = LibraryBuilderServiceTests.CreateMatchedSong("/source/a.mp3", 1, "Intro", trackNumber: 1);
            waits.MarkBuildDone($"{Album}/Intro.mp3");
            var holds = LibraryBuilderServiceTests.CreateMatchedSong("/source/b.mp3", 1, "01 - Intro", trackNumber: 2);
            holds.MarkBuildDone($"{Album}/01 - Intro.mp3");
            db.Songs.AddRange(waits, holds);
            await db.SaveChangesAsync();
        }
        var jobs = new JobManager();
        using var worker = new LibraryBuilderBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(), jobs, new LibraryBuilderProgressTracker(),
            new FakeDirectoryAvailability("/source", "/dest"), options, NullLogger<LibraryBuilderBackgroundService>.Instance);
        await worker.StartAsync(default);

        Assert.True(jobs.TryStartJob(JobType.Build, out _, out _));
        await WaitForStatusAsync(jobs, JobType.Build, "Completed");
        await worker.StopAsync(default);

        await using var after = services.CreateAsyncScope();
        var paths = await after.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().Songs
            .IgnoreQueryFilters().OrderBy(s => s.TrackNumber).Select(s => s.DestinationPath).ToListAsync();
        Assert.Equal([$"{Album}/01 - Intro.mp3", $"{Album}/02 - 01 - Intro.mp3"], paths);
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
            .AddSingleton<ILibraryBuilderService>(builder)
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

    /// <summary>Gives every queued song its numbered path, as a build does.</summary>
    private sealed class RenamingBuilder : ILibraryBuilderService
    {
        public IServiceProvider Services { get; set; } = null!;

        public async Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default)
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var resolver = scope.ServiceProvider.GetRequiredService<IDestinationPathResolver>();
            var queued = await db.Songs.IgnoreQueryFilters().Where(s => s.PreviousDestinationPath != null).ToListAsync(ct);
            foreach (var song in queued)
                song.MarkBuildDone(Path.Combine(Path.GetDirectoryName(song.DestinationPath!)!, resolver.ResolveFileName(song, TrackFileNameFormat.Numbered)));
            await db.SaveChangesAsync(ct);
            return new LibraryBuildBatchResult(queued.Count, queued.Count, 0, TimeSpan.Zero);
        }
    }

    private sealed class EmptyBuilder : ILibraryBuilderService
    {
        public Task<LibraryBuildBatchResult> ProcessNextBatchAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(new LibraryBuildBatchResult(0, 0, 0, TimeSpan.Zero));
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
