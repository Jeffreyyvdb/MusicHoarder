using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// The repair for lyrics the timing probe shifted onto the wrong chorus repeat. Each song is shifted the way
/// the probe shifts it (<see cref="LyricsTimingCheckService.ApplyProbeResult"/>), then repaired, and the
/// result is compared with the LRC the song had before the probe touched it.
/// </summary>
public class LyricsProbeShiftRepairTests
{
    private static readonly DateTime Cutoff = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    // Formatted the way LrcBuilder writes it, so an exact undo is an exact string match.
    private const string Original =
        "[00:00.50]intro\n[00:12.34]verse one\n[00:30.07]chorus\n[01:15.99]verse two\n[01:33.42]chorus\n[02:58.10]outro";

    [Fact]
    public void a_forward_shift_onto_a_later_chorus_is_taken_back_exactly()
    {
        var song = ShiftedSong(1, offsetSeconds: 63.8);

        var plan = LyricsProbeShiftRepair.Plan(song);
        LyricsProbeShiftRepair.Apply(song, plan);

        Assert.Equal(LyricsShiftRepairAction.Undo, plan.Action);
        Assert.Equal(Original, song.SyncedLyrics);
    }

    [Fact]
    public void an_offset_finer_than_the_lrc_clock_comes_back_within_one_centisecond()
    {
        // The probe shifts by its measured double but records whole milliseconds, and the LRC keeps
        // centiseconds, so the way back can land one tick off.
        var song = ShiftedSong(1, offsetSeconds: 47.12349);

        LyricsProbeShiftRepair.Apply(song, LyricsProbeShiftRepair.Plan(song));

        var restored = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);
        var expected = LyricsTimingValidator.ParseLrc(Original);
        Assert.Equal(expected.Select(l => l.Text), restored.Select(l => l.Text));
        Assert.All(expected.Zip(restored), p => Assert.InRange(Math.Abs(p.First.Start - p.Second.Start), 0, 0.0101));
    }

    [Fact]
    public void a_backward_shift_that_clamped_no_line_is_taken_back_exactly()
    {
        var song = ShiftedSong(1, offsetSeconds: -0.4);

        var plan = LyricsProbeShiftRepair.Plan(song);
        LyricsProbeShiftRepair.Apply(song, plan);

        Assert.Equal(LyricsShiftRepairAction.Undo, plan.Action);
        Assert.Equal(Original, song.SyncedLyrics);
    }

    [Fact]
    public void a_backward_shift_that_clamped_lines_at_the_start_is_refetched()
    {
        // -45s pushed the intro, the first verse and the first chorus to 0:00; their times are gone.
        var song = ShiftedSong(1, offsetSeconds: -45);

        var plan = LyricsProbeShiftRepair.Plan(song);
        LyricsProbeShiftRepair.Apply(song, plan);

        Assert.Equal(LyricsShiftRepairAction.Refetch, plan.Action);
        Assert.Equal(LyricsStatus.NotFetched, song.LyricsStatus);
        Assert.Null(song.SyncedLyrics);
        Assert.True(song.IsReadyForLyricsFetch);
    }

    [Fact]
    public void a_song_probed_twice_is_refetched_because_an_earlier_shift_may_have_clamped()
    {
        var song = ShiftedSong(1, offsetSeconds: 20);
        song.RecordLyricsSyncProbeAttempt();

        Assert.Equal(LyricsShiftRepairAction.Refetch, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public async Task the_repair_takes_back_only_verdicts_from_before_the_cutoff_and_queues_them_for_a_new_check()
    {
        await using var db = CreateDbContext();
        var forward = ShiftedSong(1, offsetSeconds: 63.8, checkedAt: Cutoff.AddDays(-1));
        var clamped = ShiftedSong(2, offsetSeconds: -45, checkedAt: Cutoff.AddDays(-2));
        var afterFix = ShiftedSong(3, offsetSeconds: 2.5, checkedAt: Cutoff.AddMinutes(5));
        var ok = NewSong(4);
        ok.ApplyLyricsSyncVerdict(LyricsSyncStatus.Ok, null);
        db.Songs.AddRange(forward, clamped, afterFix, ok);
        await db.SaveChangesAsync();
        var afterFixLrc = afterFix.SyncedLyrics;

        var dryRun = (await LyricsProbeShiftRepair.PlanAllAsync(db, Cutoff, CancellationToken.None)).Summary;
        var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, CancellationToken.None);

        Assert.Equal(dryRun, summary);
        Assert.Equal(2, summary.Total);
        Assert.Equal(1, summary.Undo);
        Assert.Equal(1, summary.Refetch);
        Assert.Equal(1, summary.Offset30To60s);
        Assert.Equal(1, summary.Offset60sOrMore);
        Assert.Equal(1, summary.RunsPastTrackEnd);

        db.ChangeTracker.Clear();
        var songs = await db.Songs.IgnoreQueryFilters().ToDictionaryAsync(s => s.Id);

        Assert.Equal(Original, songs[1].SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.NotChecked, songs[1].LyricsSyncStatus);
        Assert.Null(songs[1].LyricsSyncOffsetMs);
        Assert.Equal(0, songs[1].LyricsSyncProbeAttempts);
        Assert.Equal(LyricsProvenance.Human, songs[1].LyricsProvenance);
        Assert.Contains(1, await db.Songs.IgnoreQueryFilters().WhereDueForFreeTimingCheck().Select(s => s.Id).ToListAsync());

        Assert.Equal(LyricsStatus.NotFetched, songs[2].LyricsStatus);

        Assert.Equal(LyricsSyncStatus.Corrected, songs[3].LyricsSyncStatus);
        Assert.Equal(afterFixLrc, songs[3].SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.Ok, songs[4].LyricsSyncStatus);
    }

    [Fact]
    public async Task running_the_repair_twice_changes_nothing_the_second_time()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: 63.8));
        await db.SaveChangesAsync();

        await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, CancellationToken.None);
        var second = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, CancellationToken.None);

        Assert.Equal(0, second.Total);
        Assert.Equal(Original, (await db.Songs.IgnoreQueryFilters().SingleAsync()).SyncedLyrics);
    }

    /// <summary>A song holding <see cref="Original"/>, shifted by the probe's own code path.</summary>
    private static SongMetadata ShiftedSong(int id, double offsetSeconds, DateTime? checkedAt = null)
    {
        var song = NewSong(id);
        song.RecordLyricsSyncProbeAttempt();
        LyricsTimingCheckService.ApplyProbeResult(
            song,
            new LyricsProbeResult(LyricsSyncStatus.Corrected, null, offsetSeconds, 0.9, SpentBudget: true),
            new LyricsTimingOptions());
        Assert.Equal(LyricsSyncStatus.Corrected, song.LyricsSyncStatus);
        song.LyricsSyncCheckedAtUtc = checkedAt ?? Cutoff.AddDays(-1);
        return song;
    }

    private static SongMetadata NewSong(int id)
    {
        var song = new SongMetadata
        {
            Id = id,
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = $"/music/{id}.flac",
            FileName = $"{id}.flac",
            Extension = ".flac",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            Title = $"Song {id}",
            DurationSeconds = 190,
            EnrichmentStatus = EnrichmentStatus.Matched,
        };
        song.ApplyLyricsResult(Original, "intro\nverse one", instrumental: false, lrclibId: 100 + id, lrclibDuration: 190);
        return song;
    }

    private static MusicHoarderDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);
}
