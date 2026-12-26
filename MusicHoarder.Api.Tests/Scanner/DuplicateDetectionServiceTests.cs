using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Scanner;

public class DuplicateDetectionServiceTests
{
    [Fact]
    public async Task DetectDuplicates_FlagsLowerQualityVersions_KeepsBest()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_A", bitrate: null, size: 50_000_000),
            CreateSong(2, "/b/track.mp3", ".mp3", "FP_A", bitrate: 320, size: 10_000_000),
            CreateSong(3, "/c/track.mp3", ".mp3", "FP_A", bitrate: 128, size: 4_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(1, result.GroupsFound);
        Assert.Equal(2, result.DuplicatesFlagged);
        Assert.False(songs[0].IsDuplicate);
        Assert.Null(songs[0].DuplicateOfId);
        Assert.True(songs[1].IsDuplicate);
        Assert.Equal(1, songs[1].DuplicateOfId);
        Assert.True(songs[2].IsDuplicate);
        Assert.Equal(1, songs[2].DuplicateOfId);
    }

    [Fact]
    public async Task DetectDuplicates_IgnoresAQualityUpgradesProvisionalRow()
    {
        // The upgrade's download is the target's recording by design, and the merge sweep hard-deletes
        // its row: a link to it failed its save on the foreign key once the row was gone.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", "FP_U", bitrate: 128, size: 4_000_000),
            CreateSong(2, "/downloads/track.flac", ".flac", "FP_U", bitrate: null, size: 50_000_000));
        db.UpgradeRequests.Add(new UpgradeRequest
        {
            SongId = 1,
            OwnerUserId = MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            Status = UpgradeRequestStatus.AwaitingIngest,
            DownloadedFilePath = "/downloads/track.flac",
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db).DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Empty(await db.SongDuplicateLinks.IgnoreQueryFilters().ToListAsync());
        Assert.False((await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == 1)).IsDuplicate);
    }

    [Fact]
    public async Task DetectDuplicates_IgnoresDeletedSongs()
    {
        await using var db = CreateDbContext();
        var song1 = CreateSong(1, "/a/track.flac", ".flac", "FP_E", bitrate: null, size: 50_000_000);
        var song2 = CreateSong(2, "/b/track.mp3", ".mp3", "FP_E", bitrate: 320, size: 10_000_000);
        song2.SoftDelete();
        db.Songs.AddRange(song1, song2);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.False(song1.IsDuplicate);
    }

    [Fact]
    public async Task DetectDuplicates_ClearsOwnFlags_ButLeavesLibraryBuilderFlags()
    {
        // The builder flags a row that resolves to an already-taken destination path or track
        // position; its audio is not a duplicate of anything, so detection finds no cluster for it.
        // Detection clearing that flag made the two oscillate on every run (prod: ~100–212 flags).
        await using var db = CreateDbContext();
        var keeper = CreateSong(1, "/a/one.flac", ".flac", "FP_ONE", bitrate: null, size: 50_000_000);
        var builderFlagged = CreateSong(2, "/b/two.flac", ".flac", "FP_TWO", bitrate: null, size: 40_000_000);
        builderFlagged.Title = "Other Take";
        builderFlagged.MarkAsDuplicate(1, DuplicateFlagOwner.LibraryBuilder);
        var detectionFlagged = CreateSong(3, "/c/three.mp3", ".mp3", "FP_THREE", bitrate: 320, size: 10_000_000);
        detectionFlagged.Title = "Third Track";
        detectionFlagged.MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
        db.Songs.AddRange(keeper, builderFlagged, detectionFlagged);
        await db.SaveChangesAsync();

        var result = await CreateService(db).DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(1, result.DuplicatesCleared);
        Assert.True(songs[1].IsDuplicate);
        Assert.Equal(1, songs[1].DuplicateOfId);
        Assert.Equal(DuplicateFlagOwner.LibraryBuilder, songs[1].DuplicateFlaggedBy);
        Assert.False(songs[2].IsDuplicate);
        Assert.Null(songs[2].DuplicateOfId);
    }

    [Fact]
    public async Task DetectDuplicates_LeavesLibraryBuilderFlags_InsideConfirmedClusters()
    {
        // Same audio three times. The best copy and one loser already carry the builder's flags
        // (against song 9, a path-collision winner): detection neither clears the keeper's nor
        // rewrites the loser's, and still flags the unflagged loser itself.
        await using var db = CreateDbContext();
        var best = CreateSong(1, "/a/track.flac", ".flac", "FP_X", bitrate: null, size: 50_000_000);
        best.MarkAsDuplicate(9, DuplicateFlagOwner.LibraryBuilder);
        var builderLoser = CreateSong(2, "/b/track.mp3", ".mp3", "FP_X", bitrate: 320, size: 10_000_000);
        builderLoser.MarkAsDuplicate(9, DuplicateFlagOwner.LibraryBuilder);
        var plainLoser = CreateSong(3, "/c/track.mp3", ".mp3", "FP_X", bitrate: 128, size: 4_000_000);
        var pathWinner = CreateSong(9, "/d/other.flac", ".flac", "FP_OTHER", bitrate: null, size: 30_000_000, title: "Other");
        pathWinner.Id = 9;
        db.Songs.AddRange(best, builderLoser, plainLoser, pathWinner);
        await db.SaveChangesAsync();

        var result = await CreateService(db).DetectDuplicatesAsync();
        var rerun = await CreateService(db).DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.Equal((1, 0), (result.DuplicatesFlagged, result.DuplicatesCleared));
        Assert.Equal((0, 0), (rerun.DuplicatesFlagged, rerun.DuplicatesCleared));
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(9, songs[0].DuplicateOfId);
        Assert.Equal(DuplicateFlagOwner.LibraryBuilder, songs[0].DuplicateFlaggedBy);
        Assert.Equal(9, songs[1].DuplicateOfId);
        Assert.Equal(DuplicateFlagOwner.LibraryBuilder, songs[1].DuplicateFlaggedBy);
        Assert.True(songs[2].IsDuplicate);
        Assert.Equal(1, songs[2].DuplicateOfId);
        Assert.Equal(DuplicateFlagOwner.Detection, songs[2].DuplicateFlaggedBy);
    }

    [Fact]
    public async Task DetectDuplicates_ClearsALibraryBuilderFlag_WhenTheSongItLostToIsGone()
    {
        await using var db = CreateDbContext();
        var survivor = CreateSong(1, "/a/track.flac", ".flac", "FP_X", bitrate: null, size: 50_000_000);
        survivor.MarkAsDuplicate(9, DuplicateFlagOwner.LibraryBuilder);
        db.Songs.Add(survivor);
        await db.SaveChangesAsync();

        var result = await CreateService(db).DetectDuplicatesAsync();

        Assert.Equal((0, 1), (result.DuplicatesFlagged, result.DuplicatesCleared));
        Assert.False((await db.Songs.SingleAsync()).IsDuplicate);
    }

    [Fact]
    public async Task DetectDuplicates_TiesBreakByFileSize_ThenById()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track_small.mp3", ".mp3", "FP_G", bitrate: 320, size: 9_000_000),
            CreateSong(2, "/b/track_large.mp3", ".mp3", "FP_G", bitrate: 320, size: 10_000_000),
            CreateSong(3, "/c/track_copy.mp3", ".mp3", "FP_G", bitrate: 320, size: 10_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
        Assert.True(songs[2].IsDuplicate);
        Assert.Equal(2, songs[2].DuplicateOfId);
    }

    [Fact]
    public async Task DetectDuplicates_HandlesMultipleGroups()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track1.flac", ".flac", "FP_I", bitrate: null, size: 50_000_000, title: "Track One"),
            CreateSong(2, "/b/track1.mp3", ".mp3", "FP_I", bitrate: 320, size: 10_000_000, title: "Track One"),
            CreateSong(3, "/c/track2.flac", ".flac", "FP_J", bitrate: null, size: 40_000_000, title: "Track Two"),
            CreateSong(4, "/d/track2.mp3", ".mp3", "FP_J", bitrate: 128, size: 4_000_000, title: "Track Two"),
            CreateSong(5, "/e/unique.flac", ".flac", "FP_K", bitrate: null, size: 30_000_000, title: "Unique"));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(2, result.GroupsFound);
        Assert.Equal(2, result.DuplicatesFlagged);

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsDuplicate); // FP_I best (FLAC)
        Assert.True(songs[1].IsDuplicate);  // FP_I dup (MP3 320)
        Assert.False(songs[2].IsDuplicate); // FP_J best (FLAC)
        Assert.True(songs[3].IsDuplicate);  // FP_J dup (MP3 128)
        Assert.False(songs[4].IsDuplicate); // unique
    }

    [Fact]
    public void QualityScore_OrdersFlacAboveWavAboveLossyAboveUnknown()
    {
        var flac = CreateSong(1, "/a/track.flac", ".flac", "FP", bitrate: null, size: 50_000_000);
        var wav = CreateSong(2, "/a/track.wav", ".wav", "FP", bitrate: null, size: 100_000_000);
        var mp3High = CreateSong(3, "/a/track.mp3", ".mp3", "FP", bitrate: 320, size: 10_000_000);
        var mp3Low = CreateSong(4, "/b/track.mp3", ".mp3", "FP", bitrate: 128, size: 4_000_000);
        var mp3NoBitrate = CreateSong(5, "/c/track.mp3", ".mp3", "FP", bitrate: null, size: 4_000_000);
        var unknown = CreateSong(6, "/a/track.xyz", ".xyz", "FP", bitrate: null, size: 10_000_000);

        Assert.True(IDuplicateDetectionService.QualityScore(flac) > IDuplicateDetectionService.QualityScore(wav));
        Assert.True(IDuplicateDetectionService.QualityScore(wav) > IDuplicateDetectionService.QualityScore(mp3High));
        Assert.True(IDuplicateDetectionService.QualityScore(mp3High) > IDuplicateDetectionService.QualityScore(mp3Low));
        Assert.True(IDuplicateDetectionService.QualityScore(mp3Low) > IDuplicateDetectionService.QualityScore(mp3NoBitrate));
        Assert.True(IDuplicateDetectionService.QualityScore(mp3NoBitrate) > IDuplicateDetectionService.QualityScore(unknown));
    }

    // --- Detection v2: per-owner scoping, similarity confirmation, links table ---

    [Fact]
    public async Task DetectDuplicates_NeverGroupsAcrossOwners()
    {
        // Same fingerprint under two different (real) owners: never linked, never flagged.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_X", bitrate: null, size: 50_000_000),
            CreateSong(2, "/b/track.mp3", ".mp3", "FP_X", bitrate: 320, size: 10_000_000, owner: Guid.NewGuid()));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(0, await db.SongDuplicateLinks.CountAsync());
        var songs = await db.Songs.IgnoreQueryFilters().ToListAsync();
        Assert.All(songs, s => Assert.False(s.IsDuplicate));
    }

    [Fact]
    public async Task DetectDuplicates_MetadataBlock_ConfirmedByFingerprintSimilarity()
    {
        // Two encodings of one recording: fingerprints differ as strings but decode to similar
        // frames — this is the FLAC-vs-MP3 case the old exact-match detection missed.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "ENC_A", bitrate: null, size: 50_000_000, durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", "ENC_B", bitrate: 320, size: 10_000_000, durationSeconds: 201));
        await db.SaveChangesAsync();

        var service = CreateService(db, gate: new FakeGate(["ENC_A", "ENC_B"], similarity: 0.95));
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.GroupsFound);
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsDuplicate);
        Assert.True(songs[1].IsDuplicate);
        Assert.Equal(1, songs[1].DuplicateOfId);

        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateConfidence.Confirmed, link.Confidence);
        Assert.True(link.Reasons.HasFlag(DuplicateMatchReason.Metadata));
        Assert.True(link.Reasons.HasFlag(DuplicateMatchReason.FingerprintSimilarity));
        Assert.Equal(0.95, link.Similarity!.Value, precision: 3);
    }

    [Fact]
    public async Task DetectDuplicates_MetadataOnly_MissingFingerprints_IsSuspectedNotFlagged()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", null, bitrate: 320, size: 10_000_000, durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", null, bitrate: 128, size: 4_000_000, durationSeconds: 200));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        // Surfaced for review, but IsDuplicate is untouched so build behavior can't change on a guess.
        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(1, result.SuspectedPairs);
        var songs = await db.Songs.ToListAsync();
        Assert.All(songs, s => Assert.False(s.IsDuplicate));

        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateConfidence.Suspected, link.Confidence);
        Assert.Equal(DuplicateMatchReason.Metadata, link.Reasons);
        Assert.Null(link.Similarity);
    }

    [Fact]
    public async Task DetectDuplicates_DismissedLink_SurvivesRerun_AndSuppressesFlagging()
    {
        await using var db = CreateDbContext();
        var song1 = CreateSong(1, "/a/track.flac", ".flac", "FP_D1", bitrate: null, size: 50_000_000);
        var song2 = CreateSong(2, "/b/track.mp3", ".mp3", "FP_D1", bitrate: 320, size: 10_000_000);
        db.Songs.AddRange(song1, song2);
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = song1.OwnerUserId,
            SongIdLow = 1,
            SongIdHigh = 2,
            Status = DuplicateLinkStatus.Dismissed,
            Confidence = DuplicateConfidence.Confirmed,
            DetectedAtUtc = DateTime.UtcNow,
            DismissedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        // Exact-fingerprint evidence exists, but the user said "not duplicates" — respected forever.
        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(0, result.DuplicatesFlagged);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateLinkStatus.Dismissed, link.Status);
        var songs = await db.Songs.ToListAsync();
        Assert.All(songs, s => Assert.False(s.IsDuplicate));
    }

    [Fact]
    public async Task DetectDuplicates_PinnedKeeper_OverridesQualityElection()
    {
        await using var db = CreateDbContext();
        var flac = CreateSong(1, "/a/track.flac", ".flac", "FP_P1", bitrate: null, size: 50_000_000);
        var mp3 = CreateSong(2, "/b/track.mp3", ".mp3", "FP_P1", bitrate: 320, size: 10_000_000);
        mp3.DuplicateKeeperPinnedAtUtc = DateTime.UtcNow;
        db.Songs.AddRange(flac, mp3);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
    }

    [Fact]
    public async Task DetectDuplicates_StaleActiveLink_IsRemoved()
    {
        await using var db = CreateDbContext();
        var song1 = CreateSong(1, "/a/one.mp3", ".mp3", "FP_S1", bitrate: 320, size: 10_000_000, title: "One");
        var song2 = CreateSong(2, "/b/two.mp3", ".mp3", "FP_S2", bitrate: 320, size: 10_000_000, title: "Two");
        db.Songs.AddRange(song1, song2);
        db.SongDuplicateLinks.Add(new SongDuplicateLink
        {
            OwnerUserId = song1.OwnerUserId,
            SongIdLow = 1,
            SongIdHigh = 2,
            Status = DuplicateLinkStatus.Active,
            Confidence = DuplicateConfidence.Confirmed,
            Reasons = DuplicateMatchReason.ExactFingerprint,
            DetectedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        Assert.Equal(0, await db.SongDuplicateLinks.CountAsync());
    }

    [Fact]
    public async Task DetectDuplicates_SteadyStateRun_TracksNoSongsAndSkipsSave()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_STEADY", bitrate: null, size: 50_000_000),
            CreateSong(2, "/b/track.mp3", ".mp3", "FP_STEADY", bitrate: 320, size: 10_000_000),
            CreateSong(3, "/c/unique1.flac", ".flac", "FP_UNIQUE_1", bitrate: null, size: 40_000_000),
            CreateSong(4, "/d/unique2.flac", ".flac", "FP_UNIQUE_2", bitrate: null, size: 45_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var first = await service.DetectDuplicatesAsync();
        Assert.Equal(1, first.GroupsFound);
        Assert.Equal(1, first.DuplicatesFlagged);

        // Simulate a fresh scoped DbContext on the subsequent steady-state sweep.
        db.ChangeTracker.Clear();
        var saveCalls = 0;
        db.SavingChanges += (_, _) => saveCalls++;

        var second = await service.DetectDuplicatesAsync();

        Assert.Equal(1, second.GroupsFound);
        Assert.Equal(0, second.DuplicatesFlagged);
        Assert.Equal(0, second.DuplicatesCleared);
        Assert.Equal(0, second.SuspectedPairs);
        Assert.Empty(db.ChangeTracker.Entries<SongMetadata>());
        Assert.Equal(0, saveCalls);
    }

    [Fact]
    public async Task DetectDuplicates_ConcurrentHardDeleteOfReferencedSong_ClearsTrackerAndReturnsZeroedResult()
    {
        var dbName = Guid.NewGuid().ToString("N");
        await using (var seedDb = CreateDbContext(dbName))
        {
            seedDb.Songs.AddRange(
                CreateSong(1, "/a/track.flac", ".flac", "FP_RACE", bitrate: null, size: 50_000_000),
                CreateSong(2, "/b/track.mp3", ".mp3", "FP_RACE", bitrate: 320, size: 10_000_000));
            await seedDb.SaveChangesAsync();
        }

        // Simulate another worker hard-deleting song 2 right as detection attempts to save.
        var interceptor = new DeleteSongAndFailSaveInterceptor(dbName, songIdToDelete: 2);
        await using var db = CreateDbContext(dbName, interceptor);

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(0, result.DuplicatesFlagged);
        Assert.Equal(0, result.DuplicatesCleared);
        Assert.Equal(0, result.SuspectedPairs);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Empty(await db.SongDuplicateLinks.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task DetectDuplicates_SaveFailureWithOnlyUnrelatedSongDeleted_PropagatesException()
    {
        var dbName = Guid.NewGuid().ToString("N");
        await using (var seedDb = CreateDbContext(dbName))
        {
            seedDb.Songs.AddRange(
                CreateSong(1, "/a/track.flac", ".flac", "FP_REF", bitrate: null, size: 50_000_000),
                CreateSong(2, "/b/track.mp3", ".mp3", "FP_REF", bitrate: 320, size: 10_000_000),
                CreateSong(3, "/c/unrelated.flac", ".flac", "FP_UNRELATED", bitrate: null, size: 40_000_000));
            await seedDb.SaveChangesAsync();
        }

        // Deleting song 3 (unreferenced by any staged link or flag change) must not mask a real
        // DbUpdateException on the save for songs 1 and 2.
        var interceptor = new DeleteSongAndFailSaveInterceptor(dbName, songIdToDelete: 3);
        await using var db = CreateDbContext(dbName, interceptor);

        var service = CreateService(db);
        await Assert.ThrowsAsync<DbUpdateException>(() => service.DetectDuplicatesAsync());
    }

    private static SongMetadata CreateSong(
        int id,
        string sourcePath,
        string extension,
        string? fingerprint,
        int? bitrate,
        long size,
        Guid? owner = null,
        string title = "Test Track",
        string artist = "Test Artist",
        int? durationSeconds = null,
        string? acoustIdTrackId = null,
        string? isrc = null)
    {
        return new SongMetadata
        {
            OwnerUserId = owner ?? MusicHoarder.Api.Auth.WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            Extension = extension,
            FileSizeBytes = size,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Fingerprint = fingerprint,
            Bitrate = bitrate,
            Artist = artist,
            Title = title,
            DurationSeconds = durationSeconds,
            AcoustIdTrackId = acoustIdTrackId,
            Isrc = isrc,
        };
    }

    private static DuplicateDetectionService CreateService(
        MusicHoarderDbContext db,
        IFingerprintSimilarityGate? gate = null,
        MusicEnricherOptions? options = null)
    {
        var scopeFactory = new TestScopeFactory(db);
        return new DuplicateDetectionService(
            scopeFactory,
            new DuplicateCandidateGenerator(NullLogger<DuplicateCandidateGenerator>.Instance),
            new DuplicatePairConfirmer(gate ?? new FingerprintSimilarityGate()),
            new TestOptionsMonitor(options ?? new MusicEnricherOptions()),
            NullLogger<DuplicateDetectionService>.Instance);
    }

    private static MusicHoarderDbContext CreateDbContext(string? dbName = null, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(dbName ?? Guid.NewGuid().ToString("N"));
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new MusicHoarderDbContext(builder.Options);
    }

    /// <summary>Hard-deletes <paramref name="songIdToDelete"/> on a separate context and aborts the
    /// intercepted save with <see cref="DbUpdateException"/> to simulate a concurrent upgrade merge.</summary>
    private sealed class DeleteSongAndFailSaveInterceptor(string dbName, int songIdToDelete) : SaveChangesInterceptor
    {
        private bool _triggered;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_triggered)
            {
                _triggered = true;
                await using var otherDb = CreateDbContext(dbName);
                var song = await otherDb.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songIdToDelete, cancellationToken);
                otherDb.Songs.Remove(song);
                await otherDb.SaveChangesAsync(cancellationToken);
                throw new DbUpdateException("Simulated FK failure from concurrent hard delete.");
            }

            return result;
        }
    }

    /// <summary>Decodes only the listed fingerprint strings; every comparison returns the fixed
    /// similarity. Lets tests steer the confirm/suspect/reject verdict without real Chromaprints.</summary>
    private sealed class FakeGate(IEnumerable<string> decodable, double similarity) : IFingerprintSimilarityGate
    {
        private readonly HashSet<string> _decodable = [.. decodable];

        public bool TryDecode(string? compressed, out uint[] frames)
        {
            if (compressed is not null && _decodable.Contains(compressed))
            {
                frames = [1u];
                return true;
            }
            frames = [];
            return false;
        }

        public double Similarity(uint[] a, uint[] b) => similarity;
    }

    private sealed class TestOptionsMonitor(MusicEnricherOptions value) : IOptionsMonitor<MusicEnricherOptions>
    {
        public MusicEnricherOptions CurrentValue => value;
        public MusicEnricherOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MusicEnricherOptions, string?> listener) => null;
    }

    private sealed class TestScopeFactory(MusicHoarderDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new TestScope(db);
    }

    private sealed class TestScope(MusicHoarderDbContext db) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = new TestServiceProvider(db);
        public void Dispose() { }
    }

    private sealed class TestServiceProvider(MusicHoarderDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(MusicHoarderDbContext)) return db;
            return null;
        }
    }
}
