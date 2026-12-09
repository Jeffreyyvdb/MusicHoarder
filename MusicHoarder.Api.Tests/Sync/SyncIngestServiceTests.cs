using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sync;
using MusicHoarder.Api.Tests.Enrichment;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Sync;

public class SyncIngestServiceTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private readonly string syncedDir;

    public SyncIngestServiceTests()
    {
        syncedDir = Path.Combine(Path.GetTempPath(), $"mh-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(syncedDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(syncedDir, recursive: true); } catch { /* best effort */ }
    }

    // ── Matching ladder ─────────────────────────────────────────────────────

    [Fact]
    public async Task Ladder_FingerprintBeatsAcoustIdBeatsMbidBeatsFuzzy()
    {
        await using var db = CreateDbContext();
        var byFingerprint = Song(1, "/lib/a.mp3", fingerprint: "FP1", acoustId: "AC-other", mbid: "MB-other");
        var byAcoustId = Song(2, "/lib/b.mp3", fingerprint: "FP-other", acoustId: "AC1", mbid: "MB-other2");
        var byMbid = Song(3, "/lib/c.mp3", fingerprint: null, acoustId: null, mbid: "MB1");
        var byFuzzy = Song(4, "/lib/d.mp3", artist: "Some Artist", title: "Some Song", durationMs: 200_000);
        db.Songs.AddRange(byFingerprint, byAcoustId, byMbid, byFuzzy);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var (hit1, by1) = await service.FindExistingAsync("FP1", "AC1", "MB1", "Some Artist", "Some Song", 200_000, default);
        Assert.Equal(1, hit1!.Id);
        Assert.Equal("fingerprint", by1);

        var (hit2, by2) = await service.FindExistingAsync(null, "AC1", "MB1", "Some Artist", "Some Song", 200_000, default);
        Assert.Equal(2, hit2!.Id);
        Assert.Equal("acoustid", by2);

        var (hit3, by3) = await service.FindExistingAsync(null, null, "MB1", "Some Artist", "Some Song", 200_000, default);
        Assert.Equal(3, hit3!.Id);
        Assert.Equal("mbid", by3);

        var (hit4, by4) = await service.FindExistingAsync(null, null, null, "some artist", "SOME SONG", 201_000, default);
        Assert.Equal(4, hit4!.Id);
        Assert.Equal("fuzzy", by4);
    }

    [Fact]
    public async Task Ladder_FuzzyRespectsDurationTolerance()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, "/lib/a.mp3", artist: "Artist", title: "Song", durationMs: 200_000));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var (miss, _) = await service.FindExistingAsync(null, null, null, "Artist", "Song", 210_000, default);
        Assert.Null(miss); // 10s off > 3s tolerance

        var (hit, _) = await service.FindExistingAsync(null, null, null, "Artist", "Song", 202_000, default);
        Assert.NotNull(hit);
    }

    [Fact]
    public async Task Ladder_IgnoresDeletedSyntheticAndDemoRows()
    {
        await using var db = CreateDbContext();
        var deleted = Song(1, "/lib/a.mp3", fingerprint: "FP1");
        deleted.SoftDelete();
        var synthetic = Song(2, "/lib/b.mp3", fingerprint: "FP1");
        synthetic.IsSynthetic = true;
        var demo = Song(4, "/lib/d.mp3", fingerprint: "FP1");
        demo.OwnerUserId = WellKnownUsers.DemoId;
        db.Songs.AddRange(deleted, synthetic, demo);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var (hit, _) = await service.FindExistingAsync("FP1", null, null, null, null, null, default);
        Assert.Null(hit);
    }

    [Fact]
    public async Task Ladder_MatchesDuplicateFlaggedRows_ButPrefersCanonical()
    {
        // Duplicate rows must stay visible to the ladder: the builder flags each freshly-received
        // copy against the already-built occupant it collides with, so filtering duplicates out made
        // every push miss — and every miss wrote yet another copy.
        await using var db = CreateDbContext();
        var duplicate = Song(1, "/lib/dup.mp3", fingerprint: "FP1");
        duplicate.MarkAsDuplicate(99, DuplicateFlagOwner.Detection);
        var canonical = Song(2, "/lib/keeper.mp3", fingerprint: "FP1");
        db.Songs.AddRange(duplicate, canonical);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var (hit, by) = await service.FindExistingAsync("FP1", null, null, null, null, null, default);
        Assert.Equal(2, hit!.Id); // canonical wins despite the higher id
        Assert.Equal("fingerprint", by);

        // With only the duplicate left, it still answers — present is present.
        db.Songs.Remove(canonical);
        await db.SaveChangesAsync();

        var (dupHit, _) = await service.FindExistingAsync("FP1", null, null, null, null, null, default);
        Assert.Equal(1, dupHit!.Id);
    }

    [Fact]
    public async Task Ladder_Fuzzy_PrefersCanonicalOverDuplicate()
    {
        await using var db = CreateDbContext();
        var duplicate = Song(1, "/lib/dup.mp3", artist: "Artist", title: "Song", durationMs: 200_000);
        duplicate.MarkAsDuplicate(99, DuplicateFlagOwner.Detection);
        var canonical = Song(2, "/lib/keeper.mp3", artist: "Artist", title: "Song", durationMs: 200_000);
        db.Songs.AddRange(duplicate, canonical);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var (hit, by) = await service.FindExistingAsync(null, null, null, "Artist", "Song", 201_000, default);

        Assert.Equal(2, hit!.Id);
        Assert.Equal("fuzzy", by);
    }

    // ── Check verdicts ──────────────────────────────────────────────────────

    [Fact]
    public async Task Check_NotPresent_LowerQuality_SameOrBetter()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, "/lib/a.opus", extension: ".opus", bitrate: 128, fingerprint: "FP1"));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var notPresent = await service.CheckAsync(
            new SyncCheckRequest("FP-unknown", null, null, null, null, null, ".flac", 900), default);
        Assert.Equal(SyncVerdict.NotPresent, notPresent.Verdict);

        var lower = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900), default);
        Assert.Equal(SyncVerdict.PresentLowerQuality, lower.Verdict);
        Assert.Equal(1, lower.SongId);
        Assert.Equal("fingerprint", lower.MatchedBy);

        var sameOrBetter = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".opus", 96), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, sameOrBetter.Verdict);
    }

    [Fact]
    public async Task Check_SameFingerprintDifferentBytes_ManagedRow_ReturnsPresentDifferentBytes()
    {
        // Same fingerprint + same quality but different byte size on a MANAGED synced row means the
        // local copy is stale/corrupted (the shared-destination-path bug shipped one file's bytes
        // under many songs' metadata) — ask the pusher to re-upload.
        await using var db = CreateDbContext();
        var managed = Song(1, $"{syncedDir.Replace('\\', '/')}/Artist/track [aaaa].flac",
            extension: ".flac", bitrate: 900, fingerprint: "FP1");
        db.Songs.Add(managed); // FileSizeBytes = 1000
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var differentBytes = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900, FileSizeBytes: 2222), default);
        Assert.Equal(SyncVerdict.PresentDifferentBytes, differentBytes.Verdict);
        Assert.Equal(1, differentBytes.SongId);

        var sameBytes = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900, FileSizeBytes: 1000), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, sameBytes.Verdict);

        // An older pusher that doesn't send the size keeps the pre-repair behavior.
        var noSize = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, noSize.Verdict);
    }

    [Fact]
    public async Task Check_ReTaggedFile_WhoseBytesAnotherCopyAlreadyHolds_IsNotAByteRepair()
    {
        // Regression: a pusher whose album artist oscillates between two spellings re-tags the same
        // audio back and forth, moving the container size by a few dozen bytes each flip. The
        // fingerprint never changes, so the audio is provably identical and nothing is corrupted.
        // Reading each flip as a byte mismatch made the receiver replace the row's source in place
        // forever — one track reached 1,357 managed copies and was still rewritten ~20x/day after
        // the copies stopped. If ANY live row already holds the offered bytes, answer "present".
        await using var db = CreateDbContext();
        var managedA = Song(1, $"{syncedDir.Replace('\\', '/')}/Marvin Gaye/track [aaaa].opus",
            extension: ".opus", bitrate: 128, fingerprint: "FP1", fileSizeBytes: 2_417_900);
        var managedB = Song(2, $"{syncedDir.Replace('\\', '/')}/Marvin Gaye & Tammi Terrell/track [bbbb].opus",
            extension: ".opus", bitrate: 128, fingerprint: "FP1", fileSizeBytes: 2_417_932);
        db.Songs.AddRange(managedA, managedB);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        // Either spelling's artifact is already here byte-for-byte, so neither flip asks for a repair.
        var flipA = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".opus", 128, FileSizeBytes: 2_417_900), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, flipA.Verdict);

        var flipB = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".opus", 128, FileSizeBytes: 2_417_932), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, flipB.Verdict);
    }

    [Fact]
    public async Task Ingest_ReTaggedFile_WhoseBytesAnotherCopyAlreadyHolds_SkipsInsteadOfReplacing()
    {
        // The upload-side twin: the oscillating pusher must not rewrite the row's source either, so
        // the source file, its path and the build state all survive the flip untouched.
        await using var db = CreateDbContext();
        var pathA = Path.Combine(syncedDir, "Marvin Gaye", "track [aaaa].opus");
        Directory.CreateDirectory(Path.GetDirectoryName(pathA)!);
        await File.WriteAllBytesAsync(pathA, new byte[16]);

        var managedA = Song(1, pathA.Replace('\\', '/'),
            extension: ".opus", bitrate: 128, fingerprint: "FP1", fileSizeBytes: 2_417_900);
        var managedB = Song(2, $"{syncedDir.Replace('\\', '/')}/Marvin Gaye & Tammi Terrell/track [bbbb].opus",
            extension: ".opus", bitrate: 128, fingerprint: "FP1", fileSizeBytes: 2_417_932);
        db.Songs.AddRange(managedA, managedB);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var response = await service.IngestAsync(
            Payload(fingerprint: "FP1", extension: ".opus", bitrate: 128, fileSizeBytes: 2_417_932),
            Bytes(64), default);

        // Identical, not merely same-or-better: the fingerprint proves the audio is the very same.
        Assert.Equal(SyncUploadOutcome.SkippedIdentical, response.Outcome);
        var untouched = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == 1);
        Assert.Equal(pathA.Replace('\\', '/'), untouched.SourcePath);
        Assert.Equal(2_417_900, untouched.FileSizeBytes);
        Assert.True(File.Exists(pathA));
    }

    [Fact]
    public async Task Check_StaleBytes_NoLocalCopyHoldsThem_StillAsksForRepair()
    {
        // The heal this rule exists for must survive: when the shared-destination-path bug shipped one
        // file's bytes under many songs' metadata, EVERY local copy carried the wrong bytes, so none
        // matches what the pusher offers — and the repair still fires.
        await using var db = CreateDbContext();
        var wrongBytesA = Song(1, $"{syncedDir.Replace('\\', '/')}/Artist/track [aaaa].flac",
            extension: ".flac", bitrate: 900, fingerprint: "FP1", fileSizeBytes: 1000);
        var wrongBytesB = Song(2, $"{syncedDir.Replace('\\', '/')}/Artist/track [bbbb].flac",
            extension: ".flac", bitrate: 900, fingerprint: "FP1", fileSizeBytes: 1000);
        db.Songs.AddRange(wrongBytesA, wrongBytesB);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var repair = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900, FileSizeBytes: 2222), default);

        Assert.Equal(SyncVerdict.PresentDifferentBytes, repair.Verdict);
    }

    [Fact]
    public async Task Check_DuplicateRow_ReportsPresentSameOrBetter_EvenForBetterCandidate()
    {
        // A duplicate row is never built or served, so there is nothing to upgrade or byte-repair.
        // Answering "present" is what settles the pusher's outbox instead of it re-offering forever.
        await using var db = CreateDbContext();
        var duplicate = Song(1, $"{syncedDir.Replace('\\', '/')}/Artist/track [aaaa].opus",
            extension: ".opus", bitrate: 128, fingerprint: "FP1");
        duplicate.MarkAsDuplicate(99, DuplicateFlagOwner.Detection);
        db.Songs.Add(duplicate); // FileSizeBytes = 1000
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var betterQuality = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, betterQuality.Verdict);
        Assert.Equal(1, betterQuality.SongId);

        // A managed row with diverged bytes would normally ask for a byte repair.
        var differentBytes = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".opus", 128, FileSizeBytes: 2222), default);
        Assert.Equal(SyncVerdict.PresentSameOrBetter, differentBytes.Verdict);
    }

    [Fact]
    public async Task Check_DifferentBytes_UnmanagedRow_StaysSameOrBetter()
    {
        // A locally-scanned original legitimately differs in size from the pusher's artifact
        // (different encode of the same audio) — sync must never "repair" those away.
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, "/lib/a.flac", extension: ".flac", bitrate: 900, fingerprint: "FP1"));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var response = await service.CheckAsync(
            new SyncCheckRequest("FP1", null, null, null, null, null, ".flac", 900, FileSizeBytes: 2222), default);

        Assert.Equal(SyncVerdict.PresentSameOrBetter, response.Verdict);
    }

    // ── Upload: create ──────────────────────────────────────────────────────

    [Fact]
    public async Task Ingest_NewTrack_CreatesMatchedLockedRowAndWritesFile()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);
        var payload = Payload(fingerprint: "FP-new", extension: ".flac", bitrate: 900);

        var response = await service.IngestAsync(payload, Bytes(64), default);

        Assert.Equal(SyncUploadOutcome.Created, response.Outcome);
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(Owner, song.OwnerUserId);
        Assert.Equal(EnrichmentStatus.Matched, song.EnrichmentStatus);
        Assert.True(song.IsManuallyApproved);
        Assert.Equal("consensus+sync", song.MatchedBy);
        Assert.Equal("FP-new", song.Fingerprint);
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        Assert.Equal("Some Artist", song.Artist);
        Assert.Equal("la la la", song.PlainLyrics);
        Assert.True(File.Exists(song.SourcePath));
        Assert.StartsWith(syncedDir.Replace('\\', '/'), song.SourcePath);
        Assert.True(song.OriginalMetadataCaptured);
        Assert.Empty(Directory.GetFiles(Path.Combine(syncedDir, ".incoming"))); // temp cleaned up
    }

    // ── Upload: skip ────────────────────────────────────────────────────────

    [Fact]
    public async Task Ingest_IdenticalFingerprint_SkipsWithoutWriting()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, "/lib/a.flac", extension: ".flac", bitrate: 900, fingerprint: "FP1"));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var response = await service.IngestAsync(
            Payload(fingerprint: "FP1", extension: ".flac", bitrate: 900), Bytes(64), default);

        Assert.Equal(SyncUploadOutcome.SkippedIdentical, response.Outcome);
        Assert.Equal(1, response.SongId);
        Assert.Empty(Directory.EnumerateFiles(syncedDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Ingest_DuplicateRow_SkipsWithoutWritingAnotherCopy()
    {
        // The runaway-loop regression test: an upload whose only local match is duplicate-flagged
        // must NOT create a new row + file — the builder would flag that copy as a duplicate too,
        // making the next push miss again. One track reached 1,347 copies this way.
        await using var db = CreateDbContext();
        var duplicate = Song(1, "/lib/a.opus", extension: ".opus", bitrate: 128, fingerprint: "FP1");
        duplicate.MarkAsDuplicate(99, DuplicateFlagOwner.Detection);
        db.Songs.Add(duplicate);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var response = await service.IngestAsync(
            Payload(fingerprint: "FP1", extension: ".flac", bitrate: 900), Bytes(64), default);

        Assert.Equal(SyncUploadOutcome.SkippedSameOrBetter, response.Outcome);
        Assert.Equal(1, response.SongId);
        Assert.Empty(Directory.EnumerateFiles(syncedDir, "*", SearchOption.AllDirectories));
        Assert.Equal(1, await db.Songs.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Ingest_WorseQuality_SkipsSameOrBetter()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, "/lib/a.flac", extension: ".flac", bitrate: 900, fingerprint: "FP1", acoustId: "AC1"));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        // Different encoding (no fingerprint match), matched via AcoustID, lower tier.
        var response = await service.IngestAsync(
            Payload(fingerprint: "FP-other", acoustId: "AC1", extension: ".opus", bitrate: 320), Bytes(64), default);

        Assert.Equal(SyncUploadOutcome.SkippedSameOrBetter, response.Outcome);
    }

    // ── Upload: replace in place ────────────────────────────────────────────

    [Fact]
    public async Task Ingest_BetterQuality_ReplacesInPlacePreservingIdEnrichmentAndBuildSignal()
    {
        await using var db = CreateDbContext();
        var existing = Song(7, "/lib/a.opus", extension: ".opus", bitrate: 128,
            fingerprint: "FP-old", acoustId: "AC1", artist: "Old Artist", title: "Old Title", durationMs: 200_000);
        existing.MarkBuildDone("/dest/Old Artist/song.opus");
        db.Songs.Add(existing);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var payload = Payload(fingerprint: "FP-new", acoustId: "AC1", extension: ".flac", bitrate: 900);
        var response = await service.IngestAsync(payload, Bytes(128), default);

        Assert.Equal(SyncUploadOutcome.Replaced, response.Outcome);
        Assert.Equal(7, response.SongId);

        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(7, song.Id); // same row
        Assert.Equal(".flac", song.Extension);
        Assert.Equal("FP-new", song.Fingerprint);
        Assert.Equal("Some Artist", song.Artist); // payload metadata is authoritative
        Assert.Equal(EnrichmentStatus.Matched, song.EnrichmentStatus);
        Assert.True(song.IsManuallyApproved);
        // Destination swap armed: build re-queued, old destination remembered for pruning.
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        Assert.Null(song.DestinationPath);
        Assert.Equal("/dest/Old Artist/song.opus", song.PreviousDestinationPath);
        Assert.True(File.Exists(song.SourcePath));
    }

    [Fact]
    public async Task Ingest_Replace_MovesTheRequestThatFetchedTheOldFileToTheNewOne()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(7, "/lib/a.opus", extension: ".opus", bitrate: 128,
            fingerprint: "FP-old", acoustId: "AC1", durationMs: 200_000));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            Title = "Song",
            Artist = "Artist",
            Status = WishlistItemStatus.Downloaded,
            DownloadedFilePath = "/lib/a.opus",
            DownloadedSongId = 7,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var response = await CreateService(db).IngestAsync(
            Payload(fingerprint: "FP-new", acoustId: "AC1", extension: ".flac", bitrate: 900), Bytes(128), default);

        Assert.Equal(SyncUploadOutcome.Replaced, response.Outcome);
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(song.SourcePath, (await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).DownloadedFilePath);
    }

    /// <summary>
    /// The enrichment refresh sweep flips the matched song to Pending after the upload loaded it, while
    /// it writes the file. The upload's approval must still leave the song Matched: a locked song left in
    /// Pending is skipped by the orchestrator forever. Two connections, so Postgres only.
    /// </summary>
    [PostgresFact]
    public async Task Ingest_Replace_KeepsTheSongMatched_WhenTheRefreshSweepFlipsItBeforeTheSave()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;
        await using (var seed = database.NewContext())
        {
            var song = Song(0, "/lib/a.opus", extension: ".opus", bitrate: 128,
                fingerprint: "FP-old", acoustId: "AC1", durationMs: 200_000);
            song.DurationSeconds = 200;
            song.ProviderAttempts.Add(new SongProviderAttempt
            {
                Provider = EnrichmentProvider.AcoustID,
                Status = ProviderAttemptStatus.Matched,
                AttemptedAtUtc = DateTime.UtcNow,
            });
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        var channel = new EnrichmentPipelineChannel(new JobManager(), new EnrichmentProgressTracker());
        await using var sweepDb = database.NewContext();
        var sweep = EnrichmentRetrySweepTests.CreateService(
            sweepDb, channel,
            enabled: new HashSet<EnrichmentProvider> { EnrichmentProvider.AcoustID, EnrichmentProvider.SpotifyAPI });
        var upload = new BeforeFirstRead(Bytes(128), () => sweep.RefreshStaleStatusesAsync(default));
        await using var db = database.NewContext();

        var response = await CreateService(db).IngestAsync(
            Payload(fingerprint: "FP-new", acoustId: "AC1", extension: ".flac", bitrate: 900), upload, default);

        Assert.Equal(SyncUploadOutcome.Replaced, response.Outcome);
        Assert.True(channel.Reader.TryRead(out var flipped), "the sweep flipped the song before the upload saved");
        Assert.Equal(songId, flipped);
        await using var read = database.NewContext();
        var stored = await read.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == songId);
        Assert.True(stored.IsManuallyApproved);
        Assert.Equal(EnrichmentStatus.Matched, stored.EnrichmentStatus);
    }

    /// <summary>
    /// The timing probe shifts the song's old lyrics (and records the offset) while the upload is writing its
    /// file. The upload then stores the pusher's lyrics, which no offset was measured for: the row it loaded
    /// before the file had no offset, so a save from that copy would leave the probe's offset and verdict
    /// on the new lines. Two connections, so Postgres only.
    /// </summary>
    [PostgresFact]
    public async Task Ingest_Replace_ClearsATimingOffsetAppliedWhileTheFileWasWritten()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        int songId;
        await using (var seed = database.NewContext())
        {
            var song = Song(0, "/lib/a.opus", extension: ".opus", bitrate: 128,
                fingerprint: "FP-old", acoustId: "AC1", durationMs: 200_000);
            song.ApplyLyricsResult("[00:10.00] old words\n[00:20.00] more old words", "old words", false, 5, 200);
            seed.Songs.Add(song);
            await seed.SaveChangesAsync();
            songId = song.Id;
        }

        await using var probeDb = database.NewContext();
        var upload = new BeforeFirstRead(Bytes(128), async () =>
        {
            var song = await probeDb.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songId);
            song.RecordLyricsSyncProbeAttempt();
            LyricsTimingCheckService.ApplyProbeResult(
                song, new LyricsProbeResult(LyricsSyncStatus.Corrected, null, 20, 0.9, SpentBudget: true),
                new LyricsTimingOptions());
            await probeDb.SaveChangesAsync();
        });
        await using var db = database.NewContext();

        var response = await CreateService(db).IngestAsync(
            Payload(fingerprint: "FP-new", acoustId: "AC1", extension: ".flac", bitrate: 900), upload, default);

        Assert.Equal(SyncUploadOutcome.Replaced, response.Outcome);
        Assert.True(upload.Fired);
        await using var read = database.NewContext();
        var stored = await read.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == songId);
        Assert.Equal("[00:01.00] la la la", stored.SyncedLyrics);
        Assert.Null(stored.LyricsSyncOffsetMs);
        Assert.Null(stored.LyricsSyncShiftedAtUtc);
        Assert.Equal(LyricsSyncStatus.NotChecked, stored.LyricsSyncStatus);
        Assert.Equal(0, stored.LyricsSyncProbeAttempts);
    }

    /// <summary>An upload body that runs an action once, the first time it is read.</summary>
    private sealed class BeforeFirstRead(MemoryStream inner, Func<Task> action) : Stream
    {
        public bool Fired { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await FireAsync();
            return await inner.ReadAsync(buffer, ct);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await FireAsync();
            return await inner.ReadAsync(buffer.AsMemory(offset, count), ct);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            FireAsync().GetAwaiter().GetResult();
            return inner.Read(buffer, offset, count);
        }

        private async Task FireAsync()
        {
            if (Fired)
                return;
            Fired = true;
            await action();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Ingest_SameFingerprintDifferentBytes_ManagedRow_ReplacesInPlace()
    {
        // The upload-side twin of the PresentDifferentBytes verdict: equal quality would normally
        // skip as identical, but a managed synced row whose bytes diverged gets replaced in place —
        // new file (named from the pushed FileName), old managed file deleted, same row id.
        await using var db = CreateDbContext();
        var oldManagedPath = Path.Combine(syncedDir, "Artist", "Unknown Title [aaaa].flac");
        Directory.CreateDirectory(Path.GetDirectoryName(oldManagedPath)!);
        await File.WriteAllBytesAsync(oldManagedPath, new byte[16]);
        var managed = Song(9, oldManagedPath.Replace('\\', '/'), extension: ".flac", bitrate: 900, fingerprint: "FP1");
        db.Songs.Add(managed); // FileSizeBytes = 1000 ≠ payload's 64
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var response = await service.IngestAsync(
            Payload(fingerprint: "FP1", extension: ".flac", bitrate: 900, fileSizeBytes: 64), Bytes(64), default);

        Assert.Equal(SyncUploadOutcome.Replaced, response.Outcome);
        Assert.Equal(9, response.SongId);
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.False(File.Exists(oldManagedPath));
        Assert.True(File.Exists(song.SourcePath));
        Assert.StartsWith("Some Artist - Some Song", song.FileName);
        Assert.Equal(64, song.FileSizeBytes);
    }

    [Fact]
    public async Task Ingest_Replace_DeletesOldFileOnlyInsideManagedDir()
    {
        await using var db = CreateDbContext();

        // Old source INSIDE the managed synced dir → deleted after replace.
        var oldManagedPath = Path.Combine(syncedDir, "Artist", "old [aaaa].opus");
        Directory.CreateDirectory(Path.GetDirectoryName(oldManagedPath)!);
        await File.WriteAllBytesAsync(oldManagedPath, new byte[16]);
        var managed = Song(1, oldManagedPath.Replace('\\', '/'), extension: ".opus", bitrate: 128, fingerprint: "FP-a", acoustId: "AC-a");

        // Old source OUTSIDE the managed dir (scanned original) → left alone.
        var outsidePath = Path.Combine(Path.GetTempPath(), $"mh-outside-{Guid.NewGuid():N}.opus");
        await File.WriteAllBytesAsync(outsidePath, new byte[16]);
        var external = Song(2, outsidePath.Replace('\\', '/'), extension: ".opus", bitrate: 128, fingerprint: "FP-b", acoustId: "AC-b");

        db.Songs.AddRange(managed, external);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        try
        {
            await service.IngestAsync(Payload(fingerprint: "FP-a2", acoustId: "AC-a", extension: ".flac", bitrate: 900), Bytes(64), default);
            await service.IngestAsync(Payload(fingerprint: "FP-b2", acoustId: "AC-b", extension: ".flac", bitrate: 900), Bytes(64), default);

            Assert.False(File.Exists(oldManagedPath));
            Assert.True(File.Exists(outsidePath));
        }
        finally
        {
            try { File.Delete(outsidePath); } catch { /* best effort */ }
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ApplyLike_MatchesByFingerprint_SetsLikedAtUtc()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(Song(1, "/lib/a.flac", fingerprint: "FP-1"));
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var likedAt = new DateTime(2026, 7, 5, 10, 0, 0, DateTimeKind.Utc);
        var response = await service.ApplyLikeAsync(
            new SyncLikeRequest("FP-1", null, null, "Artist", "Song", 200_000, likedAt), default);

        Assert.True(response.Matched);
        Assert.Equal(1, response.SongId);
        Assert.Equal(likedAt, (await db.Songs.SingleAsync()).LikedAtUtc);
    }

    [Fact]
    public async Task ApplyLike_Unlike_ClearsLikedAtUtc()
    {
        await using var db = CreateDbContext();
        var song = Song(1, "/lib/a.flac", mbid: "MB-1");
        song.LikedAtUtc = DateTime.UtcNow;
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        var service = CreateService(db);

        var response = await service.ApplyLikeAsync(
            new SyncLikeRequest(null, null, "MB-1", null, null, null, LikedAtUtc: null), default);

        Assert.True(response.Matched);
        Assert.Null((await db.Songs.SingleAsync()).LikedAtUtc);
    }

    [Fact]
    public async Task ApplyLike_NoMatch_ReturnsMatchedFalse()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);

        var response = await service.ApplyLikeAsync(
            new SyncLikeRequest("FP-nope", null, null, "X", "Y", 100_000, DateTime.UtcNow), default);

        Assert.False(response.Matched);
        Assert.Null(response.SongId);
    }

    [Fact]
    public async Task Ingest_Create_AppliesPayloadLike()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);
        var likedAt = new DateTime(2026, 7, 6, 9, 0, 0, DateTimeKind.Utc);

        await service.IngestAsync(Payload(fingerprint: "FP-new", likedAtUtc: likedAt), Bytes(64), default);

        Assert.Equal(likedAt, (await db.Songs.SingleAsync()).LikedAtUtc);
    }

    [Fact]
    public async Task Ingest_Create_AppliesPayloadAcquisitionIntent()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);

        await service.IngestAsync(
            Payload(fingerprint: "FP-new", acquisitionIntent: SongAcquisitionIntent.AlbumFill),
            Bytes(64), default);

        Assert.Equal(SongAcquisitionIntent.AlbumFill, (await db.Songs.SingleAsync()).AcquisitionIntent);
    }

    [Fact]
    public async Task Ingest_PayloadWithoutIntent_DefaultsToExplicit()
    {
        // Back-compat with an older pusher that has no such field: its payload must read as the owner's
        // music, not as album fill.
        await using var db = CreateDbContext();
        var service = CreateService(db);

        await service.IngestAsync(Payload(fingerprint: "FP-new"), Bytes(64), default);

        Assert.Equal(SongAcquisitionIntent.Explicit, (await db.Songs.SingleAsync()).AcquisitionIntent);
    }

    private static SongMetadata Song(
        int id, string path, string extension = ".mp3", int? bitrate = 320, string? fingerprint = null,
        string? acoustId = null, string? mbid = null, string? artist = "Artist", string? title = "Song",
        int? durationMs = null, long fileSizeBytes = 1000)
        => new()
        {
            Id = id,
            OwnerUserId = Owner,
            SourcePath = path,
            FileSizeBytes = fileSizeBytes,
            FileName = Path.GetFileName(path),
            Extension = extension,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Fingerprint = fingerprint,
            AcoustIdTrackId = acoustId,
            MusicBrainzId = mbid,
            Artist = artist,
            Title = title,
            Bitrate = bitrate,
            DurationMs = durationMs,
            EnrichmentStatus = EnrichmentStatus.Matched,
        };

    private static SyncTrackPayload Payload(
        string? fingerprint = null, string? acoustId = null, string? mbid = null,
        string extension = ".flac", int? bitrate = 900, DateTime? likedAtUtc = null,
        long fileSizeBytes = 128,
        SongAcquisitionIntent acquisitionIntent = SongAcquisitionIntent.Explicit)
        => new(
            FileName: "Some Artist - Some Song" + extension,
            Extension: extension,
            FileSizeBytes: fileSizeBytes,
            Bitrate: bitrate,
            DurationSeconds: 200,
            DurationMs: 200_000,
            Fingerprint: fingerprint,
            Isrc: "USTEST1234567",
            MusicBrainzId: mbid,
            MusicBrainzReleaseId: null,
            MusicBrainzReleaseGroupId: null,
            SpotifyId: "spotify-id",
            AcoustIdTrackId: acoustId,
            LrclibId: null,
            Artist: "Some Artist",
            AlbumArtist: "Some Artist",
            Album: "Some Album",
            Title: "Some Song",
            Year: 2020,
            TrackNumber: 3,
            DiscNumber: 1,
            TotalDiscs: 1,
            TotalTracks: 10,
            Artists: "Some Artist",
            ArtistMusicBrainzIds: null,
            AlbumArtistMusicBrainzId: null,
            IsCompilation: false,
            ReleaseTypePrimary: "album",
            ReleaseTypes: "album",
            IsUnreleased: false,
            MatchedBy: "consensus",
            MatchConfidence: 0.97,
            PlainLyrics: "la la la",
            SyncedLyrics: "[00:01.00] la la la",
            IsInstrumental: false,
            LyricsStatus: LyricsStatus.Fetched,
            LikedAtUtc: likedAtUtc,
            AcquisitionIntent: acquisitionIntent);

    private static MemoryStream Bytes(int count) => new(Enumerable.Repeat((byte)7, count).ToArray());

    private SyncIngestService CreateService(MusicHoarderDbContext db)
    {
        var options = new StaticOptionsMonitor<SyncOptions>(new SyncOptions
        {
            Mode = SyncMode.Receive,
            ApiKey = new string('k', 40),
            SyncedSourceDirectory = syncedDir,
            DurationToleranceMs = 3000,
        });
        return new SyncIngestService(
            db, new OwnerLookupService(), new JobManager(), options,
            NullLogger<SyncIngestService>.Instance);
    }

    private static MusicHoarderDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(options);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
