using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Soulseek;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Soulseek;

public class UpgradeMergeServiceTests : IDisposable
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private readonly string stagingDir;
    private readonly string destinationDir;
    private readonly MusicVideoChannel musicVideoChannel = new();

    public UpgradeMergeServiceTests()
    {
        stagingDir = Path.Combine(Path.GetTempPath(), $"mh-upgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        destinationDir = Path.Combine(Path.GetTempPath(), $"mh-upgrade-dest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(destinationDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(stagingDir, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(destinationDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Merge_ToAPathTheRequestColumnCannotHold_LeavesTheRequestNamingNoFile()
    {
        await using var db = CreateDbContext();
        var oldSource = WriteStagingFile("old.opus");
        var longPath = "/" + new string('d', WishlistItem.MaxPathLength) + "/better.flac";
        db.Songs.AddRange(
            TargetSong(10, oldSource, extension: ".opus", bitrate: 128),
            ProvisionalSong(11, longPath, extension: ".flac", bitrate: 900, fingerprint: "FP-new"));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: longPath));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            Title = "Song",
            Artist = "Artist",
            Status = WishlistItemStatus.Downloaded,
            DownloadedFilePath = oldSource,
            DownloadedSongId = 10,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        Assert.Equal(1, await CreateService(db).SweepAsync(default));

        Assert.Equal(longPath, (await db.Songs.IgnoreQueryFilters().SingleAsync()).SourcePath);
        var request = await db.WishlistItems.IgnoreQueryFilters().SingleAsync();
        Assert.Null(request.DownloadedFilePath);
        Assert.Equal(10, request.DownloadedSongId);
    }

    [Fact]
    public async Task Merge_CountsCharactersNotUtf16Units_WhenDecidingWhetherTheRequestColumnHoldsThePath()
    {
        await using var db = CreateDbContext();
        var oldSource = WriteStagingFile("old.opus");
        // 1,100 characters outside the BMP: 2,200 UTF-16 units, but within the column's 2,048 characters.
        var path = "/" + string.Concat(Enumerable.Repeat("\U0001F3B5", 1_100)) + ".flac";
        db.Songs.AddRange(
            TargetSong(10, oldSource, extension: ".opus", bitrate: 128),
            ProvisionalSong(11, path, extension: ".flac", bitrate: 900, fingerprint: "FP-new"));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: path));
        db.WishlistItems.Add(new WishlistItem
        {
            OwnerUserId = Owner,
            Title = "Song",
            Artist = "Artist",
            Status = WishlistItemStatus.Downloaded,
            DownloadedFilePath = oldSource,
            DownloadedSongId = 10,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        Assert.Equal(1, await CreateService(db).SweepAsync(default));

        Assert.Equal(path, (await db.WishlistItems.IgnoreQueryFilters().SingleAsync()).DownloadedFilePath);
    }

    [Theory]
    [InlineData(UpgradeGoal.ExplicitEdition, ".flac", UpgradeRequestStatus.Completed)]
    [InlineData(UpgradeGoal.ExplicitEdition, ".flac", UpgradeRequestStatus.Failed, true)] // marked "Keep" while it waited
    [InlineData(UpgradeGoal.ExplicitEdition, ".mp3", UpgradeRequestStatus.Failed)]
    [InlineData(UpgradeGoal.BetterQuality, ".flac", UpgradeRequestStatus.Failed)]
    public async Task Merge_AnExplicitOriginalReplacesACleanFlac_OfTheSameTierButNeverALowerOne(
        UpgradeGoal goal, string extension, UpgradeRequestStatus expected, bool kept = false)
    {
        await using var db = CreateDbContext();
        var oldSource = WriteStagingFile("clean.flac");
        var newFile = WriteStagingFile("explicit" + extension);
        db.Songs.AddRange(
            TargetSong(10, oldSource, extension: ".flac", bitrate: 950),
            ProvisionalSong(11, newFile, extension: extension, bitrate: 320, fingerprint: "FP-new"));
        var request = AwaitingIngest(1, songId: 10, downloadedPath: newFile);
        request.Goal = goal;
        db.UpgradeRequests.Add(request);
        db.CleanEditChecks.Add(new CleanEditCheck { SongId = 10, OwnerUserId = Owner, Verdict = CleanEditVerdict.CleanMaster, KeptClean = kept });
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        var replaced = expected == UpgradeRequestStatus.Completed;
        Assert.Equal(expected, (await db.UpgradeRequests.SingleAsync()).Status);
        Assert.Equal(replaced ? newFile : oldSource, (await db.Songs.SingleAsync()).SourcePath);
        Assert.Equal(!replaced, File.Exists(oldSource));
        // The old verdict goes with the old file, so the song leaves the clean edits list.
        Assert.Equal(replaced ? 0 : 1, await db.CleanEditChecks.CountAsync());
    }

    [Fact]
    public async Task Merge_SwapsSourcePreservingIdEnrichmentAndLyrics()
    {
        await using var db = CreateDbContext();
        var oldSource = WriteStagingFile("old.opus");
        var target = TargetSong(10, oldSource, extension: ".opus", bitrate: 128, fingerprint: "FP-old");
        target.PlainLyrics = "the lyrics";
        target.SyncedLyrics = "[00:01.00] the lyrics";
        target.LyricsStatus = LyricsStatus.Fetched;
        target.MarkBuildDone("/dest/Artist/song.opus");
        // A row from before AcquiredAtUtc existed. The merge bumps IndexedAtUtc and clears
        // LibraryBuiltAtUtc, so it has to pin the acquisition date on the way through or the track
        // reads as added today.
        var acquiredStamp = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        target.LastModifiedUtc = acquiredStamp;
        target.IndexedAtUtc = acquiredStamp;
        target.AcquiredAtUtc = null;
        var newFile = WriteStagingFile("better.flac", bytes: 2048);
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new");
        db.Songs.AddRange(target, provisional);
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        var merged = await CreateService(db).SweepAsync(default);

        Assert.Equal(1, merged);
        var songs = await db.Songs.IgnoreQueryFilters().ToListAsync();
        var song = Assert.Single(songs); // provisional row hard-deleted
        Assert.Equal(10, song.Id);       // same row, Id preserved
        Assert.Equal(newFile.Replace('\\', '/'), song.SourcePath);
        Assert.Equal(".flac", song.Extension);
        Assert.Equal(900, song.Bitrate);
        Assert.Equal("FP-new", song.Fingerprint);
        // Enrichment identity + lyrics untouched.
        Assert.Equal(EnrichmentStatus.Matched, song.EnrichmentStatus);
        Assert.Equal("Artist", song.Artist);
        Assert.Equal("the lyrics", song.PlainLyrics);
        Assert.Equal(LyricsStatus.Fetched, song.LyricsStatus);
        // The track keeps its place in "recently added" — the swap is the same song, better bytes.
        Assert.Equal(acquiredStamp, song.AcquiredAtUtc);
        // Destination swap armed.
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        Assert.Equal("/dest/Artist/song.opus", song.PreviousDestinationPath);
        Assert.Null(song.DestinationPath);
        // Old managed source file removed; new file still present.
        Assert.False(File.Exists(oldSource));
        Assert.True(File.Exists(newFile));

        var request = await db.UpgradeRequests.SingleAsync();
        Assert.Equal(UpgradeRequestStatus.Completed, request.Status);
    }

    [Fact]
    public async Task Merge_ResetsMusicVideoSync_AndEnqueuesRealignment()
    {
        // The upgrade swaps in a different recording, so any existing audio↔video offset — even a
        // Manual one, nudged against the OLD audio — is stale and must be re-estimated.
        await using var db = CreateDbContext();
        var target = TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128, fingerprint: "FP-old");
        var newFile = WriteStagingFile("better.flac", bytes: 2048);
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new");
        db.Songs.AddRange(target, provisional);
        db.SongMusicVideos.Add(new SongMusicVideo
        {
            SongId = 10,
            FilePath = "/videos/clip.mp4",
            Status = MusicVideoStatus.Ready,
            SyncSource = MusicVideoSyncSource.Manual,
            SyncOffsetMs = 2400,
            FetchedAtUtc = DateTime.UtcNow,
        });
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        var merged = await CreateService(db).SweepAsync(default);

        Assert.Equal(1, merged);
        var video = await db.SongMusicVideos.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(MusicVideoSyncSource.Unaligned, video.SyncSource);
        Assert.Equal(0, video.SyncOffsetMs);
        Assert.Null(video.SyncConfidence);
        Assert.True(musicVideoChannel.Reader.TryRead(out var work));
        Assert.Equal(new MusicVideoWorkItem(10, MusicVideoWorkKind.Align), work);
    }

    [Fact]
    public async Task Merge_WithoutMusicVideo_EnqueuesNothing()
    {
        await using var db = CreateDbContext();
        var target = TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128, fingerprint: "FP-old");
        var newFile = WriteStagingFile("better.flac", bytes: 2048);
        db.Songs.AddRange(target, ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new"));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        Assert.Equal(1, await CreateService(db).SweepAsync(default));
        Assert.False(musicVideoChannel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Merge_ProcessesOwnerRows_UnderBackgroundTenantFilter()
    {
        // Regression: in production the DbContext always has an ICurrentUserAccessor, so a background
        // scope (no HTTP user) resolves the tenant filter to Guid.Empty — hiding the owner's rows
        // unless the service uses IgnoreQueryFilters. This is the exact condition under which the
        // upgrade merge sweep silently found nothing and upgrades stalled forever. A shared-name
        // in-memory DB lets us seed/assert with a permissive context while the SERVICE runs against
        // the restrictive, prod-like one.
        var dbName = Guid.NewGuid().ToString("N");
        var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;

        // Seed as the OWNER (not anonymous): the EF model cache keys on userId, so a no-accessor
        // seed would cache a *permissive* model under Guid.Empty that the background context (also
        // Empty) would then reuse — masking the bug. In prod the accessor is always present, so no
        // permissive model is ever cached under Empty.
        var newFile = WriteStagingFile("better.flac", bytes: 2048);
        await using (var seed = new MusicHoarderDbContext(opts, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser)))
        {
            var target = TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128, fingerprint: "FP-old");
            target.MarkBuildDone("/dest/Artist/song.opus");
            seed.Songs.AddRange(target, ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new"));
            seed.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
            await seed.SaveChangesAsync();
        }

        // Service runs against a context whose tenant filter resolves to Guid.Empty (prod background scope).
        await using (var backgroundDb = new MusicHoarderDbContext(opts, new AnonymousUserAccessor()))
        {
            var merged = await CreateService(backgroundDb).SweepAsync(default);
            Assert.Equal(1, merged); // would be 0 without IgnoreQueryFilters — the bug
        }

        await using var verify = new MusicHoarderDbContext(opts);
        var song = Assert.Single(await verify.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(10, song.Id);
        Assert.Equal(".flac", song.Extension);
        var request = await verify.UpgradeRequests.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(UpgradeRequestStatus.Completed, request.Status);
    }

    [Fact]
    public async Task Merge_NotReadyUntilProvisionalHasFingerprint()
    {
        await using var db = CreateDbContext();
        var newFile = WriteStagingFile("better.flac");
        db.Songs.AddRange(
            TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128),
            ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: null));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        var merged = await CreateService(db).SweepAsync(default);

        Assert.Equal(0, merged);
        var request = await db.UpgradeRequests.SingleAsync();
        Assert.Equal(UpgradeRequestStatus.AwaitingIngest, request.Status); // still waiting
        Assert.Equal(2, await db.Songs.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Merge_RejectsFileThatIsNotActuallyBetter()
    {
        await using var db = CreateDbContext();
        // Advertised as FLAC upgrade, but the real scanned file is a 96 kbps opus.
        var newFile = WriteStagingFile("liar.opus");
        db.Songs.AddRange(
            TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128),
            ProvisionalSong(11, newFile, extension: ".opus", bitrate: 96, fingerprint: "FP-new"));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        var request = await db.UpgradeRequests.SingleAsync();
        Assert.Equal(UpgradeRequestStatus.Failed, request.Status);
        Assert.Contains("not actually better", request.Error);
        var song = Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(10, song.Id);                 // target untouched
        Assert.Equal(".opus", song.Extension);
        Assert.False(File.Exists(newFile));        // rejected download cleaned up
    }

    [Fact]
    public async Task Merge_RejectsDurationMismatch()
    {
        await using var db = CreateDbContext();
        var newFile = WriteStagingFile("wrong.flac");
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new");
        provisional.DurationSeconds = 95; // target is 200s — different recording
        db.Songs.AddRange(
            TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128),
            provisional);
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        var request = await db.UpgradeRequests.SingleAsync();
        Assert.Equal(UpgradeRequestStatus.Failed, request.Status);
        Assert.Contains("duration mismatch", request.Error);
    }

    [Fact]
    public async Task Merge_FailsRequestWhenDownloadedFileVanished()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: Path.Combine(stagingDir, "gone.flac").Replace('\\', '/')));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        var request = await db.UpgradeRequests.SingleAsync();
        Assert.Equal(UpgradeRequestStatus.Failed, request.Status);
        Assert.Contains("disappeared", request.Error);
    }

    [Fact]
    public async Task Merge_ClearsStaleDuplicateFlagOnTarget()
    {
        await using var db = CreateDbContext();
        var newFile = WriteStagingFile("better.flac");
        var target = TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128);
        target.MarkAsDuplicate(11, DuplicateFlagOwner.Detection); // dedup raced and flagged target as duplicate of the provisional
        db.Songs.AddRange(target, ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new"));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        var song = Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.False(song.IsDuplicate);
        Assert.Null(song.DuplicateOfId);
    }

    // ── Provisional row's destination copy ──────────────────────────────────

    [Fact]
    public async Task Abort_KeepsDestinationFile_AnotherLiveRowStillOwns()
    {
        // Production data loss: the pipeline raced ahead and built the provisional FLAC onto the exact
        // path a DIFFERENT live FLAC row of the same track already held (the target is an .opus copy).
        // The builder's path guard let the bigger copy take the file and retired the occupant as its
        // duplicate; the merge then rejected the download and deleted "the provisional's" destination —
        // the occupant's file. The occupant must keep its file, get its dangling duplicate flag cleared,
        // and be re-copied from its own source (the file now holds the rejected download's bytes).
        await using var db = CreateDbContext();
        var sharedDestination = WriteDestinationFile("Artist/2026 - Album/01 - Song.flac");
        var target = TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128);
        target.MarkBuildDone(Path.Combine(destinationDir, "Artist/2026 - Album/01 - Song.opus"));
        var occupant = TargetSong(12, WriteStagingFile("occupant.flac"), extension: ".flac", bitrate: 900);
        occupant.MarkBuildDone(sharedDestination);
        occupant.MarkAsDuplicate(11, DuplicateFlagOwner.Detection);
        var newFile = WriteStagingFile("wrong.flac", bytes: 4096);
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new");
        provisional.DurationSeconds = 95; // target is 200s → abort
        provisional.MarkBuildDone(sharedDestination);
        db.Songs.AddRange(target, occupant, provisional);
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        Assert.Equal(UpgradeRequestStatus.Failed, (await db.UpgradeRequests.SingleAsync()).Status);
        Assert.True(File.Exists(sharedDestination));
        var songs = await db.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(new[] { 10, 12 }, songs.Select(s => s.Id));
        var storedOccupant = songs[1];
        Assert.False(storedOccupant.IsDuplicate);
        Assert.Null(storedOccupant.DuplicateOfId);
        Assert.Equal(LibraryBuildStatus.Pending, storedOccupant.LibraryBuildStatus); // re-copy armed
        Assert.Equal(sharedDestination, storedOccupant.DestinationPath);
        Assert.Equal(sharedDestination, storedOccupant.PreviousDestinationPath);
        Assert.False(File.Exists(newFile)); // rejected download still cleaned up
    }

    [Fact]
    public async Task Merge_KeepsDestinationFile_TargetStillOwns()
    {
        // Same-extension upgrade: the provisional resolved to the target's OWN destination path. The
        // successful merge must not delete that file either — the target's re-queued build swaps it.
        await using var db = CreateDbContext();
        var destination = WriteDestinationFile("Artist/2026 - Album/01 - Song.flac");
        var target = TargetSong(10, WriteStagingFile("old.flac"), extension: ".flac", bitrate: 700);
        target.MarkBuildDone(destination);
        var newFile = WriteStagingFile("better.flac", bytes: 4096);
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 1400, fingerprint: "FP-new");
        provisional.MarkBuildDone(destination);
        db.Songs.AddRange(target, provisional);
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        Assert.Equal(1, await CreateService(db).SweepAsync(default));

        Assert.True(File.Exists(destination));
        var song = Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(LibraryBuildStatus.Pending, song.LibraryBuildStatus);
        Assert.Equal(destination, song.PreviousDestinationPath); // the rebuild prunes/overwrites it
    }

    [Fact]
    public async Task Abort_DeletesProvisionalDestination_WhenNoOtherRowReferencesIt()
    {
        // The genuinely orphaned copy (its own folder, nobody else's path) is removed and the empty
        // folder pruned — through the managed-root cleaner, not a raw File.Delete.
        await using var db = CreateDbContext();
        var orphan = WriteDestinationFile("Wrong Artist/2026 - Wrong Album/01 - Song.flac");
        var newFile = WriteStagingFile("wrong.flac", bytes: 4096);
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new");
        provisional.DurationSeconds = 95;
        provisional.MarkBuildDone(orphan);
        db.Songs.AddRange(TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128), provisional);
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        Assert.False(File.Exists(orphan));
        Assert.False(Directory.Exists(Path.GetDirectoryName(orphan)));
    }

    [Fact]
    public async Task Abort_RefusesToDeleteProvisionalDestination_OutsideDestinationRoot()
    {
        // A DestinationPath outside the managed root is not library-managed (a source file, or a bug
        // upstream) — the cleaner's root guard must apply here too.
        await using var db = CreateDbContext();
        var outside = WriteStagingFile("not-managed.flac");
        var newFile = WriteStagingFile("wrong.flac", bytes: 4096);
        var provisional = ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: "FP-new");
        provisional.DurationSeconds = 95;
        provisional.MarkBuildDone(outside);
        db.Songs.AddRange(TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128), provisional);
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        Assert.Equal(UpgradeRequestStatus.Failed, (await db.UpgradeRequests.SingleAsync()).Status);
        Assert.True(File.Exists(outside));
    }

    // ── Same-recording fingerprint gate ─────────────────────────────────────

    // Real fpcalc fingerprints: FpA128 and FpAFlac are the same recording (mp3 vs flac); FpBFlac differs.
    private const string FpA128 =
        "AQAAU4ulRFHUIH70Qs0zJcHXIXyG7UefZUvxjxiVTuHw8Af1K8aj4JZ0vAo-LkeY0lqQ7BlzfFmOJo3RjjxKZiEafcafQueEH4-oG88U4dlh4Uek6IGuG5aSM0V1F7nw4LsQn1AUJWoaVLrxMwgPJruY4RXGJRKc7PiRz1DFI86JE3sOPpaCOVF05NCP_ME6pQmaKbGigmGOHD_eR8EthNKio0m0NcKe43hcPLMqjEzQ6-Af_AiS4z-e4_iOP0d_HCCIMsgIYgBQQHgiDBMCGEaMQlQoIQhDDENiCEDVGWkcsIJZELAiZBgBhARSUFUZA1QZgBmQggiGGROGCQ4QUcACEQ";
    private const string FpAFlac =
        "AQAAU4ulRFHUIH70Qs0zJcHXIXwmbKfRZ9lS_CNGpVM4PPxB_YrxKLglHa-Cj8sRprQWJHvGHF-Wo0ljtCOPklmIRp_xp9A54ccj6sYzRXh2WPgRKXqg64al5ExR3UUuPPguxCcURYmaBpVu_AzCg8kuZniFcYkEJzt-5DNU8Yhz4sSeg4-lYE4UHTn0I3-wTmmCZkqsqGCYI8eP91FwC6G06GgSbY2w5zgeF8-sCiMT9Dr4Bz-C5PiP5zi-48_RHwcgiDJIEAOAAsITYZgQwDBiFKJCCUEYYhgSQwCqzkjjgBXMgoAVIcMIICSQgqrKGKDKAMyAFEQwzJgwTHCAiAIWiA";
    private const string FpBFlac =
        "AQAAU5ESSYmkRFISHId56DhyUMd3HEfOQ8R35DCOVDbOgsqHGxJO-PjxHY5I4mEWA4-P4yN8_EN6vKLRk0SWwydO6McP48cb6NrxgML_4BJxuPjxXYK-4QcPfTmMUyIs44dzFv8Fo99A9IL_ouPx4wdzg_pxHXJx4jmqQ3tWHHZqAGGdMlQwwywTDkhLgdXKcAeEIR4Z4QwQADjCgDMCGUIFAYZSgYSwgAtjJQQAAEaUUNQZAARF1BkAAAA";

    [Fact]
    public async Task Merge_RejectsDifferentRecording_ByFingerprint()
    {
        await using var db = CreateDbContext();
        var newFile = WriteStagingFile("wrong-song.flac", bytes: 2048);
        // Duration agrees and it's a "better" FLAC — only the fingerprint reveals it's a different track.
        db.Songs.AddRange(
            TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128, fingerprint: FpA128),
            ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: FpBFlac));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        await CreateService(db).SweepAsync(default);

        var request = await db.UpgradeRequests.SingleAsync();
        Assert.Equal(UpgradeRequestStatus.Failed, request.Status);
        Assert.Contains("different recording", request.Error);
        var song = Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(".opus", song.Extension); // target untouched
        Assert.False(File.Exists(newFile));    // rejected download cleaned up
    }

    [Fact]
    public async Task Merge_AcceptsSameRecording_AcrossCodecs()
    {
        await using var db = CreateDbContext();
        var newFile = WriteStagingFile("better.flac", bytes: 2048);
        db.Songs.AddRange(
            TargetSong(10, WriteStagingFile("old.opus"), extension: ".opus", bitrate: 128, fingerprint: FpA128),
            ProvisionalSong(11, newFile, extension: ".flac", bitrate: 900, fingerprint: FpAFlac));
        db.UpgradeRequests.Add(AwaitingIngest(1, songId: 10, downloadedPath: newFile));
        await db.SaveChangesAsync();

        var merged = await CreateService(db).SweepAsync(default);

        Assert.Equal(1, merged);
        var song = Assert.Single(await db.Songs.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(".flac", song.Extension); // upgrade applied
        Assert.Equal(UpgradeRequestStatus.Completed, (await db.UpgradeRequests.SingleAsync()).Status);
    }

    // ── Strictly-better candidate filter ────────────────────────────────────

    [Fact]
    public void FilterStrictlyBetter_EnforcesTierFloorAndScoreImprovement()
    {
        static UpgradeFloor Floor(SongMetadata s) =>
            new(AudioQuality.TierFor(s.Extension), AudioQuality.Score(s), s.DurationMs);
        var opusFloor = Floor(TargetSong(1, "/x/a.opus", extension: ".opus", bitrate: 128));
        var flacFloor = Floor(TargetSong(2, "/x/b.flac", extension: ".flac", bitrate: 900));

        SlskdCandidate Candidate(string ext, int? bitrate) => new(
            "peer", new SlskdFile($@"a\song{ext}", 1000, bitrate, 200, null), true, 0, 100);

        // For a lossy target: higher-bitrate lossy and any lossless qualify; lower lossy doesn't.
        var forOpus = SlskdDownloadProvider.FilterStrictlyBetter(
            [Candidate(".mp3", 320), Candidate(".flac", null), Candidate(".opus", 96)], opusFloor);
        Assert.Equal(2, forOpus.Count);

        // For a lossless target: fat lossy never qualifies; same-tier same-score doesn't either.
        var forFlac = SlskdDownloadProvider.FilterStrictlyBetter(
            [Candidate(".mp3", 320), Candidate(".flac", 900)], flacFloor);
        Assert.Empty(forFlac);

        // Higher-bitrate FLAC over FLAC does qualify.
        var better = SlskdDownloadProvider.FilterStrictlyBetter([Candidate(".flac", 1411)], flacFloor);
        Assert.Single(better);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static SongMetadata TargetSong(
        int id, string sourcePath, string extension, int? bitrate, string? fingerprint = "FP-old") => new()
        {
            Id = id,
            OwnerUserId = Owner,
            SourcePath = sourcePath.Replace('\\', '/'),
            FileSizeBytes = 1000,
            FileName = Path.GetFileName(sourcePath),
            Extension = extension,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Fingerprint = fingerprint,
            Bitrate = bitrate,
            DurationSeconds = 200,
            DurationMs = 200_000,
            Artist = "Artist",
            Title = "Song",
            EnrichmentStatus = EnrichmentStatus.Matched,
        };

    private static SongMetadata ProvisionalSong(
        int id, string sourcePath, string extension, int? bitrate, string? fingerprint) => new()
        {
            Id = id,
            OwnerUserId = Owner,
            SourcePath = sourcePath.Replace('\\', '/'),
            FileSizeBytes = 2048,
            FileName = Path.GetFileName(sourcePath),
            Extension = extension,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Fingerprint = fingerprint,
            Bitrate = bitrate,
            DurationSeconds = 200,
            DurationMs = 200_000,
            Artist = "Artist",
            Title = "Song",
        };

    private static UpgradeRequest AwaitingIngest(int id, int songId, string downloadedPath) => new()
    {
        Id = id,
        SongId = songId,
        OwnerUserId = Owner,
        Status = UpgradeRequestStatus.AwaitingIngest,
        DownloadedFilePath = downloadedPath.Replace('\\', '/'),
        CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
    };

    private string WriteStagingFile(string name, int bytes = 1024)
    {
        var path = Path.Combine(stagingDir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path.Replace('\\', '/');
    }

    private string WriteDestinationFile(string relativePath, int bytes = 1024)
    {
        var path = Path.Combine(destinationDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private UpgradeMergeService CreateService(MusicHoarderDbContext db)
    {
        var slskd = new StaticOptionsMonitor<SlskdOptions>(new SlskdOptions
        {
            BaseUrl = "http://slskd:5030",
            ApiKey = "key",
            DownloadsDirectory = "/slskd-staging",
        });
        var enricher = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = destinationDir, // the cleaner only ever deletes under this root
            DownloadDirectory = stagingDir, // staging files count as managed → old source deletable
        });
        return new UpgradeMergeService(
            db, new JobManager(), new OwnerLookupService(), musicVideoChannel,
            new LibraryDestinationCleaner(new System.IO.Abstractions.FileSystem()), slskd, enricher,
            new MusicHoarder.Api.Assets.AudioAssetRegistry(enricher, TimeProvider.System, NullLogger<MusicHoarder.Api.Assets.AudioAssetRegistry>.Instance),
            NullLogger<UpgradeMergeService>.Instance);
    }

    private static MusicHoarderDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private sealed class AnonymousUserAccessor : ICurrentUserAccessor
    {
        public CurrentUser? User => null;
        public Guid UserId => Guid.Empty;
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
