using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Assets;
using MusicHoarder.Api.Pipeline;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;

namespace MusicHoarder.Api.Tests.Pipeline;

public class PipelinePurgeServiceTests
{
    [Fact]
    public async Task ResetPostFingerprint_ClearsDownstreamStateAndKeepsFingerprints()
    {
        var destinationPath = "/dest/Artist/Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [destinationPath] = new("audio-bytes"),
        });

        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/src/track.mp3");
        song.MarkBuildDone(destinationPath);
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        db.Songs.Add(song);
        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SpotifyTrackId = "spotify-track-1",
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, tracker) = CreateService(db, fileSystem);

        var result = await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(1, result.SongsAffected);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(1, result.SpotifyMatchesCleared);

        var reloaded = await db.Songs.Include(s => s.ProviderAttempts).SingleAsync();
        Assert.Equal("fingerprint-abc", reloaded.Fingerprint);
        Assert.Equal(180, reloaded.DurationSeconds);
        Assert.Equal(EnrichmentStatus.Pending, reloaded.EnrichmentStatus);
        Assert.Equal(LibraryBuildStatus.Pending, reloaded.LibraryBuildStatus);
        Assert.Null(reloaded.DestinationPath);
        Assert.Null(reloaded.PreviousDestinationPath);
        Assert.Empty(reloaded.ProviderAttempts);
        Assert.False(fileSystem.File.Exists(destinationPath));
        Assert.Empty(await db.SpotifyTrackLibraryMatches.ToListAsync());

        var snapshot = tracker.Get();
        Assert.Equal("completed", snapshot.Status);
        Assert.Equal("post-fingerprint", snapshot.Mode);
        Assert.Equal(1, snapshot.SongsTotal);
        Assert.Equal(1, snapshot.SongsProcessed);
        Assert.Equal(1, snapshot.FilesTotal);
        Assert.Equal(1, snapshot.FilesDeleted);
        Assert.Equal(0, snapshot.FilesFailed);
        Assert.Equal(1, snapshot.SpotifyMatchesCleared);
    }

    [Fact]
    public async Task ResetPostFingerprint_LeavesSoftDeletedSongsUntouched()
    {
        var fileSystem = new MockFileSystem();

        await using var db = CreateDbContext();
        var activeSong = CreateEnrichedSong("/src/active.mp3");
        var deletedSong = CreateEnrichedSong("/src/deleted.mp3");
        var deletedAt = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        deletedSong.DeletedAtUtc = deletedAt;
        db.Songs.AddRange(activeSong, deletedSong);
        await db.SaveChangesAsync();

        var (service, _) = CreateService(db, fileSystem);

        var result = await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(1, result.SongsAffected);

        var refreshedDeleted = await db.Songs.SingleAsync(s => s.SourcePath == "/src/deleted.mp3");
        Assert.Equal(deletedAt, refreshedDeleted.DeletedAtUtc);
        Assert.Equal(EnrichmentStatus.Matched, refreshedDeleted.EnrichmentStatus);

        var refreshedActive = await db.Songs.SingleAsync(s => s.SourcePath == "/src/active.mp3");
        Assert.Equal(EnrichmentStatus.Pending, refreshedActive.EnrichmentStatus);
    }

    [Fact]
    public async Task PurgeAll_DeletesSongsProviderAttemptsAndSpotifyMatches()
    {
        var destinationPath = "/dest/Artist/Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [destinationPath] = new("audio-bytes"),
        });

        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/src/track.mp3");
        song.MarkBuildDone(destinationPath);
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        db.Songs.Add(song);

        var deletedSong = CreateEnrichedSong("/src/deleted.mp3");
        deletedSong.DeletedAtUtc = DateTime.UtcNow;
        db.Songs.Add(deletedSong);

        db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SpotifyTrackId = "spotify-track-1",
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var (service, tracker) = CreateService(db, fileSystem);

        var result = await service.PurgeAllAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(2, result.SongsAffected);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(1, result.SpotifyMatchesCleared);
        Assert.Empty(await db.Songs.ToListAsync());
        Assert.Empty(await db.SongProviderAttempts.ToListAsync());
        Assert.Empty(await db.SpotifyTrackLibraryMatches.ToListAsync());
        Assert.False(fileSystem.File.Exists(destinationPath));

        var snapshot = tracker.Get();
        Assert.Equal("completed", snapshot.Status);
        Assert.Equal("all", snapshot.Mode);
        Assert.Equal(2, snapshot.SongsTotal);
    }

    [Fact]
    public async Task ResetPostFingerprint_IgnoresMissingDestinationFile()
    {
        var fileSystem = new MockFileSystem();

        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/src/track.mp3");
        song.MarkBuildDone("/dest/Artist/Album/01 - Track.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var (service, _) = CreateService(db, fileSystem);

        var result = await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(1, result.SongsAffected);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(0, result.FilesFailed);
    }

    [Fact]
    public async Task ResetPostFingerprint_CountsUnexpectedFilesystemErrorsAsFailed()
    {
        var destinationPath = "/dest/Artist/Album/01 - Track.mp3";

        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/src/track.mp3");
        song.MarkBuildDone(destinationPath);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });
        var tracker = new PurgeStatusTracker();
        var service = new PipelinePurgeService(
            db,
            options,
            new ThrowingCleaner(),
            new JobManager(),
            tracker,
            new StagedSourceReleaseTracker(),
            TestAudioAssets.Registry(options),
            NullLogger<PipelinePurgeService>.Instance);

        var result = await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(1, result.SongsAffected);
        Assert.Equal(0, result.FilesDeleted);
        Assert.Equal(1, result.FilesFailed);

        // DB state is still reset so the next run can re-enrich.
        var reloaded = await db.Songs.SingleAsync();
        Assert.Equal(EnrichmentStatus.Pending, reloaded.EnrichmentStatus);

        var snapshot = tracker.Get();
        Assert.Equal(1, snapshot.FilesFailed);
    }

    [Fact]
    public async Task ResetPostFingerprint_PausesAllStepsAndResumesAfter()
    {
        var fileSystem = new MockFileSystem();
        await using var db = CreateDbContext();
        db.Songs.Add(CreateEnrichedSong("/src/track.mp3"));
        await db.SaveChangesAsync();

        var jobManager = new JobManager();
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });
        var service = new PipelinePurgeService(
            db,
            options,
            new LibraryDestinationCleaner(fileSystem),
            jobManager,
            new PurgeStatusTracker(),
            new StagedSourceReleaseTracker(),
            TestAudioAssets.Registry(options),
            NullLogger<PipelinePurgeService>.Instance);

        await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        foreach (var step in new[] { JobType.Scan, JobType.Fingerprint, JobType.Enrich, JobType.Build })
        {
            Assert.False(jobManager.IsStepPaused(step), $"{step} should be resumed after purge completes.");
        }
    }

    [Fact]
    public async Task ResetPostFingerprint_DeletesFilesInParallelWithoutLosingCounts()
    {
        // Parallel.ForEachAsync over a real temp directory — MockFileSystem is not thread-safe,
        // and we want to prove prune-races between threads don't corrupt counts or orphan files.
        var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"musichoarder-purge-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var filePaths = new List<string>();
            for (var i = 0; i < 32; i++)
            {
                var album = System.IO.Path.Combine(tempRoot, "Artist", $"Album{i / 4}");
                Directory.CreateDirectory(album);
                var file = System.IO.Path.Combine(album, $"{i:00} - Track.mp3");
                await File.WriteAllTextAsync(file, "audio-bytes");
                filePaths.Add(file);
            }

            await using var db = CreateDbContext();
            for (var i = 0; i < filePaths.Count; i++)
            {
                var song = CreateEnrichedSong($"/src/track-{i}.mp3");
                song.MarkBuildDone(filePaths[i]);
                db.Songs.Add(song);
            }
            await db.SaveChangesAsync();

            var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/source",
                DestinationDirectory = tempRoot,
            });
            var cleaner = new LibraryDestinationCleaner(new FileSystem());
            var service = new PipelinePurgeService(
                db,
                options,
                cleaner,
                new JobManager(),
                new PurgeStatusTracker(),
                new StagedSourceReleaseTracker(),
                TestAudioAssets.Registry(options),
                NullLogger<PipelinePurgeService>.Instance);

            var result = await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

            Assert.Equal(filePaths.Count, result.SongsAffected);
            Assert.Equal(filePaths.Count, result.FilesDeleted);
            Assert.Equal(0, result.FilesFailed);
            foreach (var path in filePaths)
            {
                Assert.False(File.Exists(path), $"{path} should be deleted");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task PurgeAll_StillDeletesOwnerSongs_WhenQueryFilterResolvesToAnonymous()
    {
        // Reproduces the production bug: purge runs in a background DI scope with no HttpContext,
        // so ICurrentUserAccessor.UserId is Guid.Empty and the per-user query filter would match
        // zero rows. The service must bypass the filter and scope by the passed owner id instead.
        var fileSystem = new MockFileSystem();
        await using var db = CreateDbContext(new AnonymousUserAccessor());
        db.Songs.Add(CreateEnrichedSong("/src/track-1.mp3"));
        db.Songs.Add(CreateEnrichedSong("/src/track-2.mp3"));
        await db.SaveChangesAsync();

        var (service, _) = CreateService(db, fileSystem);

        var result = await service.PurgeAllAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(2, result.SongsAffected);
        Assert.Empty(await db.Songs.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task ResetPostFingerprint_KeepsDestinationOfReleasedRow_AsItsOnlyCopy()
    {
        var destinationPath = "/dest/Artist/Album/01 - Track.mp3";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [destinationPath] = new("audio-bytes"),
        });

        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/downloads/track.mp3");
        song.MarkBuildDone(destinationPath);
        song.MarkSourceReleased();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var (service, _) = CreateService(db, fileSystem);

        var result = await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal(1, result.SongsAffected);
        Assert.Equal(0, result.FilesDeleted);
        Assert.True(fileSystem.File.Exists(destinationPath));

        var reloaded = await db.Songs.SingleAsync();
        Assert.Equal(LibraryBuildStatus.Pending, reloaded.LibraryBuildStatus);
        Assert.Null(reloaded.DestinationPath);
        Assert.Equal(destinationPath, reloaded.PreviousDestinationPath);   // what the builder re-copies from
        Assert.NotNull(reloaded.SourceReleasedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purging_a_library_keeps_a_stored_library_copy_another_library_plays(bool purgeAll)
    {
        const string shared = "/dest/Artist/Album/01 - Shared.flac";
        const string alone = "/dest/Artist/Album/02 - Alone.flac";
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [shared] = new("shared"),
            [alone] = new("alone"),
        });
        await using var db = CreateDbContext();
        var sharedAsset = new AudioAsset { Sha256 = "a", StoragePath = shared, SizeBytes = 1, Container = "flac" };
        var aloneAsset = new AudioAsset { Sha256 = "b", StoragePath = alone, SizeBytes = 1, Container = "flac" };
        foreach (var (path, asset) in new[] { (shared, sharedAsset), (alone, aloneAsset) })
        {
            var mine = CreateEnrichedSong("/downloads/" + Path.GetFileName(path));
            mine.MarkBuildDone(path);
            mine.AudioAsset = asset;
            db.Songs.Add(mine);
        }
        var theirs = CreateEnrichedSong(shared);
        theirs.OwnerUserId = Guid.NewGuid();
        theirs.AudioAsset = sharedAsset;
        db.Songs.Add(theirs);
        await db.SaveChangesAsync();

        var (service, _) = CreateService(db, fileSystem);
        var owner = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId;
        var result = purgeAll
            ? await service.PurgeAllAsync(Guid.NewGuid(), owner)
            : await service.ResetPostFingerprintAsync(Guid.NewGuid(), owner);

        Assert.Equal((1, 0), (result.FilesDeleted, result.FilesFailed));
        Assert.True(fileSystem.File.Exists(shared));
        Assert.False(fileSystem.File.Exists(alone));
        Assert.Null(sharedAsset.PurgedAtUtc);
        Assert.NotNull(aloneAsset.PurgedAtUtc);
    }

    [Fact]
    public async Task Purging_a_library_marks_a_stored_file_purged_and_holds_the_claim_while_it_deletes()
    {
        const string path = "/dest/Artist/Album/01 - Alone.flac";
        await using var db = CreateDbContext();
        var asset = new AudioAsset { Sha256 = "a", StoragePath = path, SizeBytes = 1, Container = "flac" };
        var song = CreateEnrichedSong("/downloads/a.flac");
        song.MarkBuildDone(path);
        song.AudioAsset = asset;
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        var cleaner = new RecordingCleaner(db, asset);

        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });
        await new PipelinePurgeService(
                db, options, cleaner, new JobManager(), new PurgeStatusTracker(), new StagedSourceReleaseTracker(),
                TestAudioAssets.Registry(options), NullLogger<PipelinePurgeService>.Instance)
            .ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Equal((true, true), cleaner.AtDelete);
    }

    [Fact]
    public async Task A_reset_song_no_longer_names_the_stored_file_it_deleted()
    {
        const string path = "/dest/Artist/Album/01 - Alone.flac";
        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/downloads/a.flac");
        song.MarkBuildDone(path);
        song.AudioAsset = new AudioAsset { Sha256 = "a", StoragePath = path, SizeBytes = 1, Container = "flac" };
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var (service, _) = CreateService(db, new MockFileSystem(new Dictionary<string, MockFileData> { [path] = new("a") }));
        await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.Null((await db.Songs.AsNoTracking().SingleAsync()).AudioAssetId);
        Assert.NotNull((await db.AudioAssets.AsNoTracking().SingleAsync()).PurgedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_purge_stopped_halfway_leaves_no_song_that_names_a_deleted_file(bool purgeAll)
    {
        await using var db = CreateDbContext();
        var files = new Dictionary<string, MockFileData>();
        for (var i = 0; i < 250; i++)
        {
            var song = CreateEnrichedSong($"/src/{i}.mp3");
            song.MarkBuildDone($"/dest/Artist/Album/{i}.mp3");
            db.Songs.Add(song);
            files[song.DestinationPath!] = new("audio");
        }
        await db.SaveChangesAsync();
        var fileSystem = new MockFileSystem(files);
        using var stop = new CancellationTokenSource();
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
        });
        var service = new PipelinePurgeService(
            db, options, new StoppingCleaner(new LibraryDestinationCleaner(fileSystem), stop), new JobManager(),
            new PurgeStatusTracker(), new StagedSourceReleaseTracker(), TestAudioAssets.Registry(options),
            NullLogger<PipelinePurgeService>.Instance);
        var owner = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => purgeAll
            ? service.PurgeAllAsync(Guid.NewGuid(), owner, stop.Token)
            : service.ResetPostFingerprintAsync(Guid.NewGuid(), owner, stop.Token));

        db.ChangeTracker.Clear();
        var left = await db.Songs.Where(s => s.DestinationPath != null).Select(s => s.DestinationPath!).ToListAsync();
        Assert.Equal(50, left.Count);
        Assert.All(left, path => Assert.True(fileSystem.File.Exists(path)));
        Assert.Equal(50, fileSystem.Directory.GetFiles("/dest", "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_stored_file_two_batches_share_stays_until_the_last_song_on_it_is_reset(bool stopped, bool firstSongsCopy)
    {
        await using var db = CreateDbContext();
        var asset = new AudioAsset { Sha256 = "a", StoragePath = "/dest/Artist/Album/0.mp3", SizeBytes = 1, Container = "mp3" };
        var files = new Dictionary<string, MockFileData>();
        for (var i = 0; i < 250; i++)
        {
            var song = CreateEnrichedSong($"/src/{i}.mp3");
            // The last song plays the first one's library copy, or the other way round.
            song.MarkBuildDone($"/dest/Artist/Album/{(firstSongsCopy ? i : 249 - i)}.mp3");
            if (i is 0 or 249)
                song.AudioAsset = asset;
            db.Songs.Add(song);
            files[song.DestinationPath!] = new("audio");
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var fileSystem = new MockFileSystem(files);
        using var stop = new CancellationTokenSource();
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
        });
        ILibraryDestinationCleaner cleaner = new LibraryDestinationCleaner(fileSystem);
        var service = new PipelinePurgeService(
            db, options, stopped ? new StoppingCleaner(cleaner, stop) : cleaner, new JobManager(),
            new PurgeStatusTracker(), new StagedSourceReleaseTracker(), TestAudioAssets.Registry(options),
            NullLogger<PipelinePurgeService>.Instance);

        var reset = service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId, stop.Token);
        if (stopped)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reset);
        else
            await reset;

        db.ChangeTracker.Clear();
        var purged = (await db.AudioAssets.SingleAsync()).PurgedAtUtc is not null;
        var linked = await db.Songs.CountAsync(s => s.AudioAssetId != null);
        Assert.Equal(!stopped, purged);
        Assert.Equal(stopped, fileSystem.File.Exists(asset.StoragePath));
        Assert.Equal(stopped ? 2 : 0, linked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reset_keeps_a_library_copy_another_song_needs(bool asItsSource)
    {
        const string shared = "/dest/Artist/Album/1.mp3";
        await using var db = CreateDbContext();
        var song = CreateEnrichedSong("/src/1.mp3");
        song.MarkBuildDone(shared);
        var other = CreateEnrichedSong(asItsSource ? shared : "/gone/1.mp3");
        if (!asItsSource)
            other.OwnerUserId = Guid.NewGuid();
        other.MarkBuildDone(asItsSource ? "/dest/Artist/Album/2.mp3" : shared);
        db.Songs.AddRange(song, other);
        await db.SaveChangesAsync();
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [shared] = new("a"), ["/dest/Artist/Album/2.mp3"] = new("b") });

        var (service, _) = CreateService(db, files);
        await service.ResetPostFingerprintAsync(Guid.NewGuid(), MusicHoarder.Api.Auth.WellKnownUsers.OwnerId);

        Assert.True(files.File.Exists(shared));
        Assert.Equal(!asItsSource, files.File.Exists("/dest/Artist/Album/2.mp3"));
    }

    /// <summary>Asks for a stop at the first file it deletes.</summary>
    private sealed class StoppingCleaner(ILibraryDestinationCleaner inner, CancellationTokenSource stop) : ILibraryDestinationCleaner
    {
        public void DeleteManagedPathAndPrune(string path, string destinationRoot)
        {
            stop.Cancel();
            inner.DeleteManagedPathAndPrune(path, destinationRoot);
        }
    }

    private sealed class RecordingCleaner(MusicHoarderDbContext db, AudioAsset asset) : ILibraryDestinationCleaner
    {
        public (bool RowsSaved, bool ClaimHeld)? AtDelete { get; private set; }

        public void DeleteManagedPathAndPrune(string path, string destinationRoot)
        {
            var saved = asset.PurgedAtUtc is not null && !db.ChangeTracker.HasChanges();
            using var giveUp = new CancellationTokenSource();
            var claim = MusicHoarder.Api.Assets.AudioAssetRegistry.ClaimAsync(giveUp.Token);
            AtDelete = (saved, !claim.IsCompleted);
            giveUp.Cancel();
            // The claim can still be granted after the cancel, when the purge lets go before the cancellation
            // runs. It is process-wide, so dropping it unreleased hangs every later test that needs it.
            _ = claim.ContinueWith(
                granted => granted.Result.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
        }
    }

    private sealed class AnonymousUserAccessor : MusicHoarder.Api.Auth.ICurrentUserAccessor
    {
        public MusicHoarder.Api.Auth.CurrentUser? User => null;
        public Guid UserId => Guid.Empty;
    }

    private sealed class ThrowingCleaner : ILibraryDestinationCleaner
    {
        public void DeleteManagedPathAndPrune(string path, string destinationRoot)
            => throw new IOException("simulated permission error");
    }

    private static (PipelinePurgeService service, PurgeStatusTracker tracker) CreateService(
        MusicHoarderDbContext db,
        IFileSystem fileSystem)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });
        var cleaner = new LibraryDestinationCleaner(fileSystem);
        var tracker = new PurgeStatusTracker();
        var service = new PipelinePurgeService(
            db,
            options,
            cleaner,
            new JobManager(),
            tracker,
            new StagedSourceReleaseTracker(),
            TestAudioAssets.Registry(options),
            NullLogger<PipelinePurgeService>.Instance);
        return (service, tracker);
    }

    private static SongMetadata CreateEnrichedSong(string sourcePath)
    {
        var song = new SongMetadata
        {
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = ".mp3",
            FileSizeBytes = 1234L,
            LastModifiedUtc = new DateTime(2026, 1, 1),
            IndexedAtUtc = new DateTime(2026, 1, 1),
            Fingerprint = "fingerprint-abc",
            DurationSeconds = 180,
            DurationMs = 180_000,
            Bitrate = 320,
            Artist = "Original",
            Title = "Original",
            Album = "Original",
        };
        song.CaptureOriginalMetadata();
        song.ApplyEnrichmentMatch(new EnrichmentMatchData(
            Artist: "New Artist",
            AlbumArtist: "New AlbumArtist",
            Title: "New Title",
            Year: 2024,
            TrackNumber: 1,
            MusicBrainzId: "mb-1",
            MusicBrainzReleaseId: "mbrel-1",
            SpotifyId: "sp-1",
            AcoustIdTrackId: "acid-1",
            Isrc: "ISRC-NEW",
            MatchedBy: "AcoustID",
            AdjustedScore: 0.9,
            WarningsJson: null,
            RecommendedStatus: EnrichmentStatus.Matched,
            Album: "New Album"));
        return song;
    }

    private static MusicHoarderDbContext CreateDbContext(
        MusicHoarder.Api.Auth.ICurrentUserAccessor? currentUser = null)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return currentUser is null
            ? new MusicHoarderDbContext(options)
            : new MusicHoarderDbContext(options, currentUser);
    }
}
