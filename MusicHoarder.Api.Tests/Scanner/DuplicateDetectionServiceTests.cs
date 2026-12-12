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
    public async Task DetectDuplicates_PrefersMp3HighBitrate_OverLowBitrate()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track128.mp3", ".mp3", "FP_B", bitrate: 128, size: 4_000_000),
            CreateSong(2, "/b/track320.mp3", ".mp3", "FP_B", bitrate: 320, size: 10_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
        Assert.Null(songs[1].DuplicateOfId);
    }

    [Fact]
    public async Task DetectDuplicates_PrefersMatchedCopy_OverBiggerUnmatchedTwin()
    {
        // Identical audio, equal format: one copy is enriched-Matched with verified tags, the other is
        // a bigger file that never matched (e.g. mislabeled — same recording under a wrong title).
        // Electing the unmatched one as "best" would knock the correctly-tagged copy out of the build.
        await using var db = CreateDbContext();
        var matched = CreateSong(1, "/a/survival tactics.flac", ".flac", "FP_M", bitrate: null, size: 22_000_000);
        matched.EnrichmentStatus = EnrichmentStatus.Matched;
        var mislabeled = CreateSong(2, "/b/survivors guilt.flac", ".flac", "FP_M", bitrate: null, size: 23_000_000);
        db.Songs.AddRange(matched, mislabeled);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[0].IsDuplicate);
        Assert.True(songs[1].IsDuplicate);
        Assert.Equal(1, songs[1].DuplicateOfId);
    }

    [Fact]
    public async Task DetectDuplicates_PrefersBuiltCopy_OverBiggerUnbuiltTwin()
    {
        // At equal quality and enrichment standing, flagging the already-built copy would orphan its
        // destination file and rebuild the same audio under a new name — keep the built one as best.
        await using var db = CreateDbContext();
        var unbuilt = CreateSong(1, "/a/track.flac", ".flac", "FP_N", bitrate: null, size: 23_000_000);
        unbuilt.EnrichmentStatus = EnrichmentStatus.Matched;
        var built = CreateSong(2, "/b/track.flac", ".flac", "FP_N", bitrate: null, size: 22_000_000);
        built.EnrichmentStatus = EnrichmentStatus.Matched;
        built.MarkBuildDone("/dest/Artist/Album/01 - Track.flac");
        db.Songs.AddRange(unbuilt, built);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
    }

    [Fact]
    public async Task DetectDuplicates_NoGroupsWithSingleTrack()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track1.flac", ".flac", "FP_C", bitrate: null, size: 50_000_000, title: "Track One"),
            CreateSong(2, "/b/track2.mp3", ".mp3", "FP_D", bitrate: 320, size: 10_000_000, title: "Track Two"));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(0, result.DuplicatesFlagged);

        var songs = await db.Songs.ToListAsync();
        Assert.All(songs, s => Assert.False(s.IsDuplicate));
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
    public async Task DetectDuplicates_IgnoresNullFingerprints()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track1.mp3", ".mp3", null, bitrate: 320, size: 10_000_000),
            CreateSong(2, "/b/track2.mp3", ".mp3", null, bitrate: 128, size: 4_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
    }

    [Fact]
    public async Task DetectDuplicates_IgnoresEmptyFingerprints()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track1.mp3", ".mp3", "", bitrate: 320, size: 10_000_000),
            CreateSong(2, "/b/track2.mp3", ".mp3", "", bitrate: 128, size: 4_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
    }

    [Fact]
    public async Task DetectDuplicates_ClearsPreviousDuplicateFlags_WhenSourceFileRemoved()
    {
        await using var db = CreateDbContext();
        var song1 = CreateSong(1, "/a/track.flac", ".flac", "FP_F", bitrate: null, size: 50_000_000);
        var song2 = CreateSong(2, "/b/track.mp3", ".mp3", "FP_F", bitrate: 320, size: 10_000_000);
        song2.MarkAsDuplicate(1, DuplicateFlagOwner.Detection);
        db.Songs.AddRange(song1, song2);
        await db.SaveChangesAsync();

        song1.Fingerprint = "FP_NEW";
        song1.Title = "Different Track";
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(1, result.DuplicatesCleared);
        Assert.False(songs[0].IsDuplicate);
        Assert.False(songs[1].IsDuplicate);
        Assert.Null(songs[1].DuplicateOfId);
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
        db.Songs.AddRange(best, builderLoser, plainLoser);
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
    public async Task DetectDuplicates_TiesBreakByFileSize_ThenById()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track_small.mp3", ".mp3", "FP_G", bitrate: 320, size: 9_000_000),
            CreateSong(2, "/b/track_large.mp3", ".mp3", "FP_G", bitrate: 320, size: 10_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
    }

    [Fact]
    public async Task DetectDuplicates_IdempotentOnRerun()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_H", bitrate: null, size: 50_000_000),
            CreateSong(2, "/b/track.mp3", ".mp3", "FP_H", bitrate: 320, size: 10_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result1 = await service.DetectDuplicatesAsync();
        Assert.Equal(1, result1.DuplicatesFlagged);

        var result2 = await service.DetectDuplicatesAsync();
        Assert.Equal(0, result2.DuplicatesFlagged);
        Assert.Equal(0, result2.DuplicatesCleared);

        // Idempotent on the links table too: still exactly one row for the pair.
        Assert.Equal(1, await db.SongDuplicateLinks.CountAsync());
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
    public async Task DetectDuplicates_PrefersFlacOverAllMp3Bitrates()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", "FP_L", bitrate: 320, size: 10_000_000),
            CreateSong(2, "/b/track.flac", ".flac", "FP_L", bitrate: null, size: 50_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.True(songs[0].IsDuplicate);
        Assert.Equal(2, songs[0].DuplicateOfId);
        Assert.False(songs[1].IsDuplicate);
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

    [Fact]
    public async Task DetectDuplicates_LibraryBuilderSkipsDuplicates()
    {
        await using var db = CreateDbContext();
        var flac = CreateSong(1, "/a/track.flac", ".flac", "FP_M", bitrate: null, size: 50_000_000);
        flac.EnrichmentStatus = EnrichmentStatus.Matched;
        flac.LyricsStatus = LyricsStatus.Fetched;
        var mp3 = CreateSong(2, "/b/track.mp3", ".mp3", "FP_M", bitrate: 320, size: 10_000_000);
        mp3.EnrichmentStatus = EnrichmentStatus.Matched;
        mp3.LyricsStatus = LyricsStatus.Fetched;
        db.Songs.AddRange(flac, mp3);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.DetectDuplicatesAsync();

        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();

        Assert.True(songs[0].IsReadyForBuild);
        Assert.False(songs[1].IsReadyForBuild);
    }

    [Fact]
    public async Task DetectDuplicates_IgnoresDemoSongs()
    {
        // The demo tenant's real-file rows (IsSynthetic == false) must stay out of duplicate
        // detection entirely — a shared fingerprint must not flag either side.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_N", bitrate: null, size: 50_000_000),
            CreateSong(2, "/demo/track.mp3", ".mp3", "FP_N", bitrate: 320, size: 10_000_000,
                owner: MusicHoarder.Api.Auth.WellKnownUsers.DemoId));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        var songs = await db.Songs.IgnoreQueryFilters().ToListAsync();
        Assert.All(songs, s => Assert.False(s.IsDuplicate));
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
    public async Task DetectDuplicates_StrongQualifier_PreventsLiveVsStudioPairing()
    {
        // NormalizeForSearch strips "(Live)" so both titles share a metadata block key — the
        // strong-qualifier gate must still keep them apart.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", null, bitrate: 320, size: 10_000_000, title: "My Song", durationSeconds: 200),
            CreateSong(2, "/b/track live.mp3", ".mp3", null, bitrate: 320, size: 10_000_000, title: "My Song (Live)", durationSeconds: 200));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.SuspectedPairs);
        Assert.Equal(0, await db.SongDuplicateLinks.CountAsync());
    }

    [Fact]
    public async Task DetectDuplicates_LowSimilarity_DropsPairEntirely()
    {
        // Decodable fingerprints that strongly disagree are proof of different recordings — the
        // pair isn't even surfaced as suspected, despite identical metadata.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "ENC_A", bitrate: null, size: 50_000_000, durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", "ENC_B", bitrate: 320, size: 10_000_000, durationSeconds: 200));
        await db.SaveChangesAsync();

        var service = CreateService(db, gate: new FakeGate(["ENC_A", "ENC_B"], similarity: 0.30));
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(0, result.SuspectedPairs);
        Assert.Equal(0, await db.SongDuplicateLinks.CountAsync());
    }

    [Fact]
    public async Task DetectDuplicates_MidSimilarity_IsSuspected()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "ENC_A", bitrate: null, size: 50_000_000, durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", "ENC_B", bitrate: 320, size: 10_000_000, durationSeconds: 200));
        await db.SaveChangesAsync();

        var service = CreateService(db, gate: new FakeGate(["ENC_A", "ENC_B"], similarity: 0.70));
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(1, result.SuspectedPairs);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateConfidence.Suspected, link.Confidence);
        Assert.Equal(0.70, link.Similarity!.Value, precision: 3);
    }

    [Fact]
    public async Task DetectDuplicates_DurationMismatch_PreventsMetadataPairing()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", null, bitrate: 320, size: 10_000_000, durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", null, bitrate: 128, size: 4_000_000, durationSeconds: 210));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.SuspectedPairs);
        Assert.Equal(0, await db.SongDuplicateLinks.CountAsync());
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
    public async Task DetectDuplicates_SharedAcoustId_PairsDespiteDifferentMetadata()
    {
        // A mistagged copy (different title/artist) still pairs via the shared AcoustID track id and
        // is confirmed by fingerprint similarity.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/proper.flac", ".flac", "ENC_A", bitrate: null, size: 50_000_000,
                title: "Proper Title", artist: "Proper Artist", acoustIdTrackId: "acoustid-123"),
            CreateSong(2, "/b/mistagged.mp3", ".mp3", "ENC_B", bitrate: 320, size: 10_000_000,
                title: "Wrong Title", artist: "Wrong Artist", acoustIdTrackId: "acoustid-123"));
        await db.SaveChangesAsync();

        var service = CreateService(db, gate: new FakeGate(["ENC_A", "ENC_B"], similarity: 0.92));
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.GroupsFound);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.True(link.Reasons.HasFlag(DuplicateMatchReason.AcoustIdTrack));
        Assert.True(link.Reasons.HasFlag(DuplicateMatchReason.FingerprintSimilarity));
    }

    [Fact]
    public async Task DetectDuplicates_SharedIsrc_WithoutFingerprints_IsSuspectedOnly()
    {
        // ISRC alone never auto-confirms — dirty tags share ISRCs.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/a.mp3", ".mp3", null, bitrate: 320, size: 10_000_000,
                title: "Title A", artist: "Artist A", isrc: "USABC1234567"),
            CreateSong(2, "/b/b.mp3", ".mp3", null, bitrate: 128, size: 4_000_000,
                title: "Title B", artist: "Artist B", isrc: "us-abc-12-34567"));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.GroupsFound);
        Assert.Equal(1, result.SuspectedPairs);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateMatchReason.Isrc, link.Reasons);
        Assert.Equal(DuplicateConfidence.Suspected, link.Confidence);
        var songs = await db.Songs.ToListAsync();
        Assert.All(songs, s => Assert.False(s.IsDuplicate));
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
    public async Task DetectDuplicates_ExactFingerprint_ConfirmsWithoutAudioComparison()
    {
        // Byte-identical compressed fingerprints are the strongest evidence there is: the pair is
        // Confirmed at similarity 1.0 even when a decoded comparison would have rejected it.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_SAME", bitrate: null, size: 50_000_000),
            CreateSong(2, "/b/track.mp3", ".mp3", "FP_SAME", bitrate: 320, size: 10_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db, gate: new FakeGate(["FP_SAME"], similarity: 0.10));
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.GroupsFound);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateConfidence.Confirmed, link.Confidence);
        Assert.Equal(DuplicateMatchReason.ExactFingerprint, link.Reasons);
        Assert.Equal(1.0, link.Similarity!.Value, precision: 3);
    }

    [Fact]
    public async Task DetectDuplicates_OversizedBlock_IsStillResolvedToOneKeeper()
    {
        // A block over DuplicateMaxBlockSize (dozens of copies of one track, say) is expanded in
        // overlapping windows rather than n² at once, and the windows still join into one cluster:
        // one keeper, every other copy flagged as its duplicate.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/1.mp3", ".mp3", "FP_BIG", bitrate: 128, size: 4_000_000),
            CreateSong(2, "/a/2.mp3", ".mp3", "FP_BIG", bitrate: 128, size: 4_000_000),
            CreateSong(3, "/a/3.mp3", ".mp3", "FP_BIG", bitrate: 128, size: 4_000_000),
            CreateSong(4, "/a/4.mp3", ".mp3", "FP_BIG", bitrate: 128, size: 4_000_000),
            CreateSong(5, "/a/5.flac", ".flac", "FP_BIG", bitrate: 1000, size: 30_000_000));
        await db.SaveChangesAsync();

        var service = CreateService(db, options: new MusicEnricherOptions { DuplicateMaxBlockSize = 2 });
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.GroupsFound);
        Assert.Equal(4, await db.SongDuplicateLinks.CountAsync());
        var songs = await db.Songs.OrderBy(s => s.Id).ToListAsync();
        Assert.False(songs[4].IsDuplicate);
        Assert.All(songs.Take(4), s =>
        {
            Assert.True(s.IsDuplicate);
            Assert.Equal(5, s.DuplicateOfId);
        });
    }

    [Fact]
    public async Task DetectDuplicates_MetadataBlock_KeysOnThePrimaryArtist()
    {
        // "Main Artist feat. Guest" and "Main Artist" are one recording's credit written two ways;
        // the block key uses the primary artist so a featuring credit can't hide a duplicate.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", null, bitrate: 320, size: 10_000_000,
                artist: "Main Artist feat. Guest", title: "Same Song", durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", null, bitrate: 128, size: 4_000_000,
                artist: "Main Artist", title: "Same Song", durationSeconds: 202));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.SuspectedPairs);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateMatchReason.Metadata, link.Reasons);
    }

    [Fact]
    public async Task DetectDuplicates_MetadataBlock_RequiresBothDurations()
    {
        // Metadata agreement is the weakest signal, so it only counts when both durations are known
        // and agree — an unknown duration is not "close enough".
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", null, bitrate: 320, size: 10_000_000, durationSeconds: 200),
            CreateSong(2, "/b/track.mp3", ".mp3", null, bitrate: 128, size: 4_000_000, durationSeconds: null));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(0, result.SuspectedPairs);
        Assert.Equal(0, await db.SongDuplicateLinks.CountAsync());
    }

    [Theory]
    [InlineData(200, 205, true)]   // within twice the 3s metadata tolerance
    [InlineData(200, 210, false)]  // outside it: a drifted tag or a different edit
    [InlineData(200, null, true)]  // an unknown duration never blocks an identifier match
    public async Task DetectDuplicates_SharedAcoustId_HonoursTheLooseDurationTolerance(
        int durationA, int? durationB, bool expectPair)
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/a.mp3", ".mp3", null, bitrate: 320, size: 10_000_000,
                title: "Title A", artist: "Artist A", durationSeconds: durationA, acoustIdTrackId: "acoustid-xyz"),
            CreateSong(2, "/b/b.mp3", ".mp3", null, bitrate: 128, size: 4_000_000,
                title: "Title B", artist: "Artist B", durationSeconds: durationB, acoustIdTrackId: "acoustid-xyz"));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(expectPair ? 1 : 0, result.SuspectedPairs);
        Assert.Equal(expectPair ? 1 : 0, await db.SongDuplicateLinks.CountAsync());
    }

    [Fact]
    public async Task DetectDuplicates_AccumulatesReasons_AcrossBlockingStrategies()
    {
        // One pair found by two independent strategies carries both reasons on its single link.
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            CreateSong(1, "/a/track.mp3", ".mp3", null, bitrate: 320, size: 10_000_000,
                durationSeconds: 200, isrc: "USABC1234567"),
            CreateSong(2, "/b/track.mp3", ".mp3", null, bitrate: 128, size: 4_000_000,
                durationSeconds: 200, isrc: "USABC1234567"));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.SuspectedPairs);
        var link = Assert.Single(await db.SongDuplicateLinks.ToListAsync());
        Assert.Equal(DuplicateMatchReason.Isrc | DuplicateMatchReason.Metadata, link.Reasons);
        Assert.Equal(DuplicateConfidence.Suspected, link.Confidence);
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
    public async Task DetectDuplicates_PartialChanges_TracksOnlyChangedSongs_AndProjectsNarrowColumnSet()
    {
        await using var db = CreateDbContext();
        var mappedColumnCount = db.Model.FindEntityType(typeof(SongMetadata))!.GetProperties().Count();
        Assert.Equal(19, DuplicateDetectionService.DetectColumns.Names.Count);
        Assert.True(DuplicateDetectionService.DetectColumns.Names.Count < mappedColumnCount);

        db.Songs.AddRange(
            CreateSong(1, "/a/track.flac", ".flac", "FP_PARTIAL", bitrate: null, size: 50_000_000),
            CreateSong(2, "/b/track.mp3", ".mp3", "FP_PARTIAL", bitrate: 320, size: 10_000_000),
            CreateSong(3, "/c/unique1.flac", ".flac", "FP_U1", bitrate: null, size: 40_000_000),
            CreateSong(4, "/d/unique2.flac", ".flac", "FP_U2", bitrate: null, size: 41_000_000),
            CreateSong(5, "/e/unique3.flac", ".flac", "FP_U3", bitrate: null, size: 42_000_000));
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();

        var service = CreateService(db);
        var result = await service.DetectDuplicatesAsync();

        Assert.Equal(1, result.GroupsFound);
        Assert.Equal(1, result.DuplicatesFlagged);
        Assert.Equal(0, result.DuplicatesCleared);

        var trackedSong = Assert.Single(db.ChangeTracker.Entries<SongMetadata>());
        Assert.Equal(2, trackedSong.Entity.Id);
        Assert.True(trackedSong.Entity.IsDuplicate);
        Assert.Equal(1, trackedSong.Entity.DuplicateOfId);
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
