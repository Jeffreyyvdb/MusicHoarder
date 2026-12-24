using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class EnrichmentRetrySweepTests
{
    [PostgresFact]
    public async Task Refresh_FlipsToPending_WhenNewProviderEnabled()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var song = AddSong(db, EnrichmentStatus.NeedsReview);
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI });

        await service.RefreshStaleStatusesAsync(CancellationToken.None);

        var updated = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.Pending, updated.EnrichmentStatus);
        Assert.True(channel.Reader.TryRead(out var enqueued));
        Assert.Equal(song.Id, enqueued);
    }

    [PostgresFact]
    public async Task Refresh_LeavesStatus_WhenAllEnabledProvidersTerminal()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var song = AddSong(db, EnrichmentStatus.NeedsReview);
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.SpotifyAPI,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI });

        await service.RefreshStaleStatusesAsync(CancellationToken.None);

        var updated = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.NeedsReview, updated.EnrichmentStatus);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [PostgresFact]
    public async Task Refresh_SkipsManuallyApprovedSong_EvenWhenMissingProvider()
    {
        // A locked song missing a newly-enabled provider must NOT be flipped to Pending — the
        // orchestrator skips manually-approved songs, so flipping it would strand it in Pending.
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var song = AddSong(db, EnrichmentStatus.Matched);
        song.IsManuallyApproved = true;
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI });

        await service.RefreshStaleStatusesAsync(CancellationToken.None);

        var updated = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [PostgresFact]
    public async Task Refresh_SkipsDemoSong_EvenWithZeroAttempts()
    {
        // Real-file demo rows are seeded terminal-Matched with NO provider attempts, so without the
        // demo exclusion the refresh sweep would see them as "missing every provider", flip them to
        // Pending and re-enrich them — overwriting the curated demo metadata on every boot.
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var song = AddSong(db, EnrichmentStatus.Matched, owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId);
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI });

        await service.RefreshStaleStatusesAsync(CancellationToken.None);

        var updated = await db.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.False(channel.Reader.TryRead(out _));
    }

    /// <summary>
    /// A person approves the song after the sweep has read it and before the sweep writes. The
    /// approval must survive: a locked song left in Pending is skipped by the orchestrator forever.
    /// Only a real database shows it, since the race is between two connections.
    /// </summary>
    [PostgresFact]
    public async Task Refresh_KeepsAnApprovalMadeBetweenItsLoadAndItsWrite()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;
        await using (var seed = database.NewContext())
        {
            var song = AddSong(seed, EnrichmentStatus.NeedsReview);
            song.ProviderAttempts.Add(new SongProviderAttempt
            {
                Provider = EnrichmentProvider.AcoustID,
                Status = ProviderAttemptStatus.NoMatch,
                AttemptedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        var approveAfterLoad = new AfterCandidateLoad(async ct =>
        {
            await using var reviewer = database.NewContext();
            var row = await reviewer.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songId, ct);
            row.EnrichmentStatus = EnrichmentStatus.Matched;
            row.EnrichmentError = null;
            row.LockManualApproval();
            await reviewer.SaveChangesAsync(ct);
        });
        await using var sweepDb = database.NewContext(interceptors: approveAfterLoad);
        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            sweepDb, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI });

        await service.RefreshStaleStatusesAsync(CancellationToken.None);

        Assert.True(approveAfterLoad.Fired, "the approval ran after the sweep loaded its candidates");
        await using var read = database.NewContext();
        var stored = await read.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == songId);
        Assert.True(stored.IsManuallyApproved);
        Assert.Equal(EnrichmentStatus.Matched, stored.EnrichmentStatus);
    }

    [PostgresFact]
    public Task Retry_KeepsAnApprovalMadeAfterItPickedTheSong()
        => AssertKeepsAnApprovalMadeAfterPickingTheSong(s => s.RetryStaleStatusesAsync(CancellationToken.None));

    [PostgresFact]
    public Task AlgorithmStale_KeepsAnApprovalMadeAfterItPickedTheSong()
        => AssertKeepsAnApprovalMadeAfterPickingTheSong(s => s.EnqueueAlgorithmStaleSongsAsync(CancellationToken.None));

    /// <summary>
    /// The two sweeps that reset songs from scratch had the same race: an approval made after they picked the
    /// song must keep its status, its match and its provider attempts. A second song shows the sweep did run.
    /// </summary>
    private static async Task AssertKeepsAnApprovalMadeAfterPickingTheSong(
        Func<EnrichmentBackgroundService, Task> sweep)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int approvedId, untouchedId;
        await using (var seed = database.NewContext())
        {
            var songs = new[] { AddSong(seed, EnrichmentStatus.NeedsReview), AddSong(seed, EnrichmentStatus.NeedsReview) };
            foreach (var song in songs)
            {
                song.LastEnrichmentAlgorithmVersion = EnrichmentAlgorithm.CurrentVersion - 1;
                song.MatchedBy = "AcoustID";
                song.ProviderAttempts.Add(new SongProviderAttempt
                {
                    Provider = EnrichmentProvider.AcoustID,
                    Status = ProviderAttemptStatus.Matched,
                    AttemptedAtUtc = DateTime.UtcNow,
                });
            }
            await seed.SaveChangesAsync();
            (approvedId, untouchedId) = (songs[0].Id, songs[1].Id);
        }

        var approveAfterPick = new AfterFirstSongsQuery(async ct =>
        {
            await using var reviewer = database.NewContext();
            var row = await reviewer.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == approvedId, ct);
            row.EnrichmentStatus = EnrichmentStatus.Matched;
            row.LockManualApproval();
            await reviewer.SaveChangesAsync(ct);
        });
        await using var sweepDb = database.NewContext(interceptors: approveAfterPick);
        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            sweepDb, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID },
            retryNeedsReview: true);

        await sweep(service);

        Assert.True(approveAfterPick.Fired, "the approval ran after the sweep picked its songs");
        await using var read = database.NewContext();
        var stored = await read.Songs.IgnoreQueryFilters().AsNoTracking()
            .Include(s => s.ProviderAttempts)
            .ToDictionaryAsync(s => s.Id);
        Assert.True(stored[approvedId].IsManuallyApproved);
        Assert.Equal(EnrichmentStatus.Matched, stored[approvedId].EnrichmentStatus);
        Assert.Equal("AcoustID", stored[approvedId].MatchedBy);
        Assert.Single(stored[approvedId].ProviderAttempts);
        Assert.Equal(EnrichmentStatus.Pending, stored[untouchedId].EnrichmentStatus);
        Assert.Empty(stored[untouchedId].ProviderAttempts);
        Assert.True(channel.Reader.TryRead(out var enqueued));
        Assert.Equal(untouchedId, enqueued);
        Assert.False(channel.Reader.TryRead(out _));
    }

    /// <summary>Runs an action once, right after the sweep's first read of the songs table.</summary>
    private sealed class AfterFirstSongsQuery(Func<CancellationToken, Task> action) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (!Fired && command.CommandText.Contains("FROM \"Songs\""))
            {
                Fired = true;
                await action(ct);
            }
            return result;
        }
    }

    /// <summary>Runs an action once, right after the sweep's query that loads songs with their attempts.</summary>
    private sealed class AfterCandidateLoad(Func<CancellationToken, Task> action) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (!Fired && command.CommandText.Contains("LEFT JOIN \"SongProviderAttempts\""))
            {
                Fired = true;
                await action(ct);
            }
            return result;
        }
    }

    [Fact]
    public async Task EnqueueMissing_SkipsDemoSong()
    {
        await using var db = CreateDb();
        AddSong(db, EnrichmentStatus.Matched, owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId);
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.SpotifyAPI, EnrichmentProvider.YeTracker });

        await service.EnqueueSongsMissingProvidersAsync(CancellationToken.None);

        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Retry_ResetsNeedsReview_WhenFlagSet_PreservesCurrentMetadata()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.NeedsReview);
        // Capture original + apply enrichment so RestoreOriginalMetadata would
        // change Title/Artist if invoked with restoreOriginal: true.
        song.CaptureOriginalMetadata();
        song.OriginalTitle = "Original Title";
        song.OriginalArtist = "Original Artist";
        song.Title = "Edited Title";
        song.Artist = "Edited Artist";
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID },
            retryNeedsReview: true);

        await service.RetryStaleStatusesAsync(CancellationToken.None);

        var updated = await db.Songs
            .Include(s => s.ProviderAttempts)
            .AsNoTracking()
            .SingleAsync();
        Assert.Equal(EnrichmentStatus.Pending, updated.EnrichmentStatus);
        Assert.Empty(updated.ProviderAttempts);
        // Critical: current (edited) metadata must be preserved — only an
        // explicit user reset should restore originals.
        Assert.Equal("Edited Title", updated.Title);
        Assert.Equal("Edited Artist", updated.Artist);
        Assert.True(channel.Reader.TryRead(out var enqueued));
        Assert.Equal(song.Id, enqueued);
    }

    [Fact]
    public async Task Retry_NoOp_WhenBothFlagsOff()
    {
        await using var db = CreateDb();
        AddSong(db, EnrichmentStatus.NeedsReview);
        AddSong(db, EnrichmentStatus.Failed);
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(db, channel, enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID });

        await service.RetryStaleStatusesAsync(CancellationToken.None);

        var statuses = await db.Songs.AsNoTracking().Select(s => s.EnrichmentStatus).ToListAsync();
        Assert.Contains(EnrichmentStatus.NeedsReview, statuses);
        Assert.Contains(EnrichmentStatus.Failed, statuses);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task EnqueueMissing_EnqueuesMatchedSong_WhenNewProviderHasNoAttempt_WithoutFlippingStatus()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.SpotifyAPI,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.SpotifyAPI, EnrichmentProvider.YeTracker });

        await service.EnqueueSongsMissingProvidersAsync(CancellationToken.None);

        var updated = await db.Songs.AsNoTracking().SingleAsync();
        // Status must NOT be flipped — the orchestrator re-runs the missing provider in-place.
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.True(channel.Reader.TryRead(out var enqueued));
        Assert.Equal(song.Id, enqueued);
    }

    [Fact]
    public async Task EnqueueMissing_SkipsSong_WhenAllEnabledProvidersAttempted()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.SpotifyAPI,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.YeTracker,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.SpotifyAPI, EnrichmentProvider.YeTracker });

        await service.EnqueueSongsMissingProvidersAsync(CancellationToken.None);

        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task EnqueueMissing_SkipsManuallyApprovedSong()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        song.IsManuallyApproved = true;
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.SpotifyAPI,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.SpotifyAPI, EnrichmentProvider.YeTracker });

        await service.EnqueueSongsMissingProvidersAsync(CancellationToken.None);

        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task EnqueueMissing_SkipsNonEnrichableSong()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        // Strip everything a provider could act on.
        song.Fingerprint = null;
        song.DurationSeconds = null;
        song.Artist = null;
        song.Title = null;
        song.Isrc = null;
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(
            db, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.SpotifyAPI, EnrichmentProvider.YeTracker });

        await service.EnqueueSongsMissingProvidersAsync(CancellationToken.None);

        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AlgorithmStale_ResetsReviewRow_BelowCurrentVersion_AndEnqueues()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.NeedsReview);
        song.LastEnrichmentAlgorithmVersion = EnrichmentAlgorithm.CurrentVersion - 1;
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            SongId = song.Id,
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.NoMatch,
            AttemptedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(db, channel, enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID });

        await service.EnqueueAlgorithmStaleSongsAsync(CancellationToken.None);

        var updated = await db.Songs.Include(s => s.ProviderAttempts).AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.Pending, updated.EnrichmentStatus);
        Assert.Empty(updated.ProviderAttempts);
        Assert.True(channel.Reader.TryRead(out var enqueued));
        Assert.Equal(song.Id, enqueued);
    }

    [Fact]
    public async Task AlgorithmStale_SkipsMatchedRow()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        song.LastEnrichmentAlgorithmVersion = EnrichmentAlgorithm.CurrentVersion - 1;
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(db, channel, enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID });

        await service.EnqueueAlgorithmStaleSongsAsync(CancellationToken.None);

        var updated = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.Matched, updated.EnrichmentStatus);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AlgorithmStale_SkipsRowAlreadyAtCurrentVersion()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.NeedsReview);
        song.LastEnrichmentAlgorithmVersion = EnrichmentAlgorithm.CurrentVersion;
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(db, channel, enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID });

        await service.EnqueueAlgorithmStaleSongsAsync(CancellationToken.None);

        var updated = await db.Songs.AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.NeedsReview, updated.EnrichmentStatus);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(true, false)]  // demo owner
    [InlineData(false, true)]  // manually approved
    public async Task AlgorithmStale_SkipsDemoAndManuallyApprovedRows(bool demo, bool manuallyApproved)
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.NeedsReview,
            owner: demo ? MusicHoarder.Api.Auth.WellKnownUsers.DemoId : null);
        song.LastEnrichmentAlgorithmVersion = EnrichmentAlgorithm.CurrentVersion - 1;
        song.IsManuallyApproved = manuallyApproved;
        await db.SaveChangesAsync();

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        var service = CreateService(db, channel, enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID });

        await service.EnqueueAlgorithmStaleSongsAsync(CancellationToken.None);

        var updated = await db.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal(EnrichmentStatus.NeedsReview, updated.EnrichmentStatus);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task LyricsBackfill_FetchesOnlyEligibleStrandedSongs()
    {
        await using var db = CreateDb();
        // Eligible: matched/needs-review with NotFetched lyrics and a name.
        var matchedStranded = AddSong(db, EnrichmentStatus.Matched);
        var reviewStranded = AddSong(db, EnrichmentStatus.NeedsReview);
        // Ineligible.
        var pending = AddSong(db, EnrichmentStatus.Pending);
        var alreadyFetched = AddSong(db, EnrichmentStatus.Matched);
        alreadyFetched.LyricsStatus = LyricsStatus.Fetched;
        var demoStranded = AddSong(db, EnrichmentStatus.Matched, owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId);
        await db.SaveChangesAsync();

        var orchestrator = new RecordingOrchestrator();
        var service = CreateService(db, orchestrator);

        await service.BackfillMissingLyricsAsync(CancellationToken.None);

        Assert.Equal(
            new[] { matchedStranded.Id, reviewStranded.Id }.OrderBy(x => x),
            orchestrator.FetchedSongIds.OrderBy(x => x));
    }

    [Fact]
    public async Task LyricsBackfill_Disabled_FetchesNothing()
    {
        await using var db = CreateDb();
        AddSong(db, EnrichmentStatus.Matched);
        await db.SaveChangesAsync();

        var orchestrator = new RecordingOrchestrator();
        var service = CreateService(db, orchestrator, enableLyricsBackfill: false);

        await service.BackfillMissingLyricsAsync(CancellationToken.None);

        Assert.Empty(orchestrator.FetchedSongIds);
    }

    [Fact]
    public async Task LyricsRecheck_PicksUpImprovableOutcomesOnly()
    {
        await using var db = CreateDb();
        // Improvable: LRCLIB may have gained lyrics (or an LRC) since these resolved.
        var notFound = AddSong(db, EnrichmentStatus.Matched);
        notFound.LyricsStatus = LyricsStatus.NotFound;
        var failed = AddSong(db, EnrichmentStatus.Matched);
        failed.LyricsStatus = LyricsStatus.Failed;
        var plainOnly = AddSong(db, EnrichmentStatus.NeedsReview);
        plainOnly.LyricsStatus = LyricsStatus.Fetched;
        plainOnly.PlainLyrics = "a line";

        // Terminal or owned by another sweep.
        var synced = AddSong(db, EnrichmentStatus.Matched);
        synced.LyricsStatus = LyricsStatus.Fetched;
        synced.SyncedLyrics = "[00:01.00] a line";
        var instrumental = AddSong(db, EnrichmentStatus.Matched);
        instrumental.LyricsStatus = LyricsStatus.Instrumental;
        var neverFetched = AddSong(db, EnrichmentStatus.Matched);   // backfill sweep's job
        var demo = AddSong(db, EnrichmentStatus.Matched, owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId);
        demo.LyricsStatus = LyricsStatus.NotFound;
        await db.SaveChangesAsync();

        var orchestrator = new RecordingOrchestrator();
        var service = CreateService(db, orchestrator);

        await service.RecheckStaleLyricsAsync(CancellationToken.None);

        Assert.Equal(
            new[] { notFound.Id, failed.Id, plainOnly.Id }.OrderBy(x => x),
            orchestrator.RecheckedSongIds.OrderBy(x => x));
    }

    [Fact]
    public async Task LyricsRecheck_SkipsSongsStillWithinTheirBackoff()
    {
        await using var db = CreateDb();
        var due = AddSong(db, EnrichmentStatus.Matched);
        due.LyricsStatus = LyricsStatus.NotFound;
        due.LyricsNextRecheckAfterUtc = DateTime.UtcNow.AddMinutes(-1);
        var notDue = AddSong(db, EnrichmentStatus.Matched);
        notDue.LyricsStatus = LyricsStatus.NotFound;
        notDue.LyricsNextRecheckAfterUtc = DateTime.UtcNow.AddDays(3);
        await db.SaveChangesAsync();

        var orchestrator = new RecordingOrchestrator();
        var service = CreateService(db, orchestrator);

        await service.RecheckStaleLyricsAsync(CancellationToken.None);

        Assert.Equal([due.Id], orchestrator.RecheckedSongIds);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task LyricsSweeps_WakeTheBuilder_UnlessItIsPaused(bool recheck, bool paused)
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        if (recheck)
            song.LyricsStatus = LyricsStatus.NotFound;
        await db.SaveChangesAsync();

        var jobs = new JobManager();
        if (paused)
            jobs.PauseStep(JobType.Build);
        var service = CreateService(db, new RecordingOrchestrator { FindsLyrics = true }, jobs: jobs);

        await (recheck
            ? service.RecheckStaleLyricsAsync(CancellationToken.None)
            : service.BackfillMissingLyricsAsync(CancellationToken.None));

        Assert.Equal(paused, jobs.IsStepPaused(JobType.Build));
        Assert.Equal(paused ? "Paused" : "Running", jobs.GetStepSnapshot(JobType.Build).Status);
    }

    [Fact]
    public async Task LyricsRecheck_Disabled_ChecksNothing()
    {
        await using var db = CreateDb();
        var song = AddSong(db, EnrichmentStatus.Matched);
        song.LyricsStatus = LyricsStatus.NotFound;
        await db.SaveChangesAsync();

        var orchestrator = new RecordingOrchestrator();
        var service = CreateService(db, orchestrator, enableLyricsRecheck: false);

        await service.RecheckStaleLyricsAsync(CancellationToken.None);

        Assert.Empty(orchestrator.RecheckedSongIds);
    }

    private static SongMetadata AddSong(MusicHoarderDbContext db, EnrichmentStatus status, Guid? owner = null)
    {
        var song = new SongMetadata
        {
            OwnerUserId = owner ?? MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = $"/source/{Guid.NewGuid():N}.mp3",
            FileName = "song.mp3",
            Extension = ".mp3",
            FileSizeBytes = 1_000,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = "Title",
            Fingerprint = "fp",
            DurationSeconds = 200,
            DurationMs = 200_000,
            EnrichmentStatus = status,
        };
        db.Songs.Add(song);
        return song;
    }

    private static MusicHoarderDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    internal static EnrichmentBackgroundService CreateService(
        MusicHoarderDbContext db,
        EnrichmentPipelineChannel channel,
        IReadOnlySet<EnrichmentProvider> enabled,
        bool retryNeedsReview = false,
        bool retryFailed = false,
        Action<SongMetadata>? onApplicabilityCheck = null)
    {
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            RetryNeedsReviewOnStartup = retryNeedsReview,
            RetryFailedOnStartup = retryFailed,
        });

        return new EnrichmentBackgroundService(
            new SimpleScopeFactory(db),
            new JobManager(),
            new EnrichmentProgressTracker(),
            channel,
            new StubOrchestrator(enabled, onApplicabilityCheck),
            opts,
            NullLogger<EnrichmentBackgroundService>.Instance);
    }

    private static EnrichmentBackgroundService CreateService(
        MusicHoarderDbContext db,
        IEnrichmentOrchestrator orchestrator,
        bool enableLyricsBackfill = true,
        bool enableLyricsRecheck = true,
        JobManager? jobs = null)
    {
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            EnableLyricsBackfillSweep = enableLyricsBackfill,
            EnableLyricsRecheckSweep = enableLyricsRecheck,
        });

        return new EnrichmentBackgroundService(
            new SimpleScopeFactory(db),
            jobs ?? new JobManager(),
            new EnrichmentProgressTracker(),
            new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker()),
            orchestrator,
            opts,
            NullLogger<EnrichmentBackgroundService>.Instance);
    }

    private sealed class RecordingOrchestrator : IEnrichmentOrchestrator
    {
        private readonly List<int> _fetched = [];
        private readonly List<int> _rechecked = [];
        public bool FindsLyrics { get; init; }
        public IReadOnlyList<int> FetchedSongIds => _fetched;
        public IReadOnlyList<int> RecheckedSongIds => _rechecked;

        public Task<EnrichmentOutcome> ProcessSongAsync(int songId, CancellationToken ct = default)
            => Task.FromResult(EnrichmentOutcome.Skipped);

        public Task<IReadOnlySet<EnrichmentProvider>> GetEnabledProviderEnumsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlySet<EnrichmentProvider>>(new HashSet<EnrichmentProvider>());

        public Task<IReadOnlySet<EnrichmentProvider>> GetApplicableProvidersAsync(
            SongMetadata song, CancellationToken ct = default) => GetEnabledProviderEnumsAsync(ct);

        public Task<bool> FetchLyricsForSongAsync(int songId, CancellationToken ct = default)
        {
            lock (_fetched) _fetched.Add(songId);
            return Task.FromResult(FindsLyrics);
        }

        public Task<bool> RecheckLyricsForSongAsync(int songId, bool force = false, CancellationToken ct = default)
        {
            lock (_rechecked) _rechecked.Add(songId);
            return Task.FromResult(FindsLyrics);
        }
    }

    private sealed class StubOrchestrator(
        IReadOnlySet<EnrichmentProvider> enabled, Action<SongMetadata>? onApplicabilityCheck = null) : IEnrichmentOrchestrator
    {
        public Task<EnrichmentOutcome> ProcessSongAsync(int songId, CancellationToken ct = default)
            => Task.FromResult(EnrichmentOutcome.Skipped);

        public Task<IReadOnlySet<EnrichmentProvider>> GetEnabledProviderEnumsAsync(CancellationToken ct = default) => Task.FromResult(enabled);

        public Task<IReadOnlySet<EnrichmentProvider>> GetApplicableProvidersAsync(
            SongMetadata song, CancellationToken ct = default)
        {
            onApplicabilityCheck?.Invoke(song);
            return GetEnabledProviderEnumsAsync(ct);
        }

        public Task<bool> FetchLyricsForSongAsync(int songId, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> RecheckLyricsForSongAsync(int songId, bool force = false, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class SimpleScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new SimpleScope(new SimpleProvider(db));
    }

    private sealed class SimpleScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;
        public void Dispose() { }
    }

    private sealed class SimpleProvider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(MusicHoarderDbContext) ? db : null;
    }
}
