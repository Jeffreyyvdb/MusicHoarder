using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

/// <summary>
/// The repair for lyrics the timing probe shifted onto the wrong chorus repeat. Each song is shifted the way
/// the probe shifts it (<see cref="LyricsTimingCheckService.ApplyProbeResult"/>), then repaired, and the
/// result is compared with the LRC the song had before the probe touched it.
/// </summary>
public class LyricsProbeShiftRepairTests
{
    /// <summary>When the test songs were shifted.</summary>
    private static readonly DateTime ShiftTime = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    // Formatted the way LrcBuilder writes it, so an exact undo is an exact string match.
    private const string Original =
        "[00:00.50]intro\n[00:12.34]verse one\n[00:30.07]chorus\n[01:15.99]verse two\n[01:33.42]chorus\n[02:58.10]outro";

    // What LRCLIB serves for that entry: the same lines, with the tags and the blank line the probe's shift dropped.
    private const string OriginalFromLrclib = "[ar:Artist]\n[ti:Song]\n" + Original + "\n";

    private const string Fresh = "[00:04.25]new words\n[00:24.50]from somewhere else";

    private const string Plain = "intro\nverse one";

    // --- What one song gets ---

    [Fact]
    public void a_forward_shift_onto_a_later_chorus_is_taken_back_exactly()
    {
        var song = ShiftedSong(1, offsetSeconds: 63.8);

        var plan = LyricsProbeShiftRepair.Plan(song);

        Assert.Equal(LyricsShiftRepairAction.Undo, plan.Action);
        Assert.Equal(Original, plan.RestoredLrc);
    }

    [Fact]
    public void an_offset_finer_than_the_lrc_clock_comes_back_within_one_centisecond()
    {
        // The probe shifts by its measured double but records whole milliseconds, and the LRC keeps
        // centiseconds, so the way back can land one tick off.
        var song = ShiftedSong(1, offsetSeconds: 47.12349);

        var restored = LyricsTimingValidator.ParseLrc(LyricsProbeShiftRepair.Plan(song).RestoredLrc);

        var expected = LyricsTimingValidator.ParseLrc(Original);
        Assert.Equal(expected.Select(l => l.Text), restored.Select(l => l.Text));
        Assert.All(expected.Zip(restored), p => Assert.InRange(Math.Abs(p.First.Start - p.Second.Start), 0, 0.0101));
    }

    [Fact]
    public void a_backward_shift_that_clamped_no_line_is_taken_back_exactly()
    {
        var plan = LyricsProbeShiftRepair.Plan(ShiftedSong(1, offsetSeconds: -0.4));

        Assert.Equal(LyricsShiftRepairAction.Undo, plan.Action);
        Assert.Equal(Original, plan.RestoredLrc);
    }

    [Fact]
    public void a_backward_shift_that_clamped_lines_needs_the_original()
    {
        // -45s pushed the intro, the first verse and the first chorus to 0:00; their times are gone.
        Assert.Equal(LyricsShiftRepairAction.Refetch, LyricsProbeShiftRepair.Plan(ShiftedSong(1, offsetSeconds: -45)).Action);
    }

    [Fact]
    public void a_song_probed_twice_needs_the_original_because_an_earlier_shift_may_have_clamped()
    {
        var song = ShiftedSong(1, offsetSeconds: 20);
        song.RecordLyricsSyncProbeAttempt();

        Assert.Equal(LyricsShiftRepairAction.Refetch, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public void lyrics_a_line_of_which_starts_before_a_forward_offset_were_not_shifted_by_it()
    {
        // An offset left behind on lyrics that replaced the shifted ones: undoing +20s would pull 4.25s and
        // 24.50s to 0.00s and 4.50s.
        var song = ShiftedSong(1, offsetSeconds: 20);
        song.SyncedLyrics = Fresh;

        var plan = LyricsProbeShiftRepair.Plan(song);

        Assert.Equal(LyricsShiftRepairAction.Skip, plan.Action);
        Assert.Contains("not shifted", plan.Reason);
    }

    [Fact]
    public void lyrics_that_changed_after_the_shift_are_left_alone_even_after_a_later_verify()
    {
        // The verify button refreshes the verdict's time but not the shift's, so a check after the new lyrics
        // arrived does not make the old offset look current.
        var song = ShiftedSong(1, offsetSeconds: -0.4);
        song.LyricsTextChangedAtUtc = song.LyricsSyncShiftedAtUtc!.Value.AddMinutes(1);
        song.ApplyLyricsSyncVerdict(LyricsSyncStatus.Ok, null);

        Assert.Equal(LyricsShiftRepairAction.Skip, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public void an_offset_that_rounds_to_zero_moved_nothing_and_is_left_alone()
    {
        // Shifting by 0 would only rewrite the LRC, dropping its tags.
        var song = ShiftedSong(1, offsetSeconds: 0.0004);
        Assert.Equal(0, song.LyricsSyncOffsetMs);

        Assert.Equal(LyricsShiftRepairAction.Skip, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public void an_unrecorded_shift_under_lyrics_that_changed_before_a_later_verdict_must_be_proven_first()
    {
        // With no shift time, a verdict that is not the shift's own says nothing about when the shift happened,
        // so the new lyrics may have arrived after it.
        var song = LegacyShiftUnderReplacedLyrics();

        Assert.Equal(LyricsShiftRepairAction.Refetch, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public void an_unrecorded_shift_whose_verdict_is_its_own_is_still_undone_on_its_own()
    {
        var song = ShiftedSong(1, offsetSeconds: 20, legacy: true);

        Assert.Equal(LyricsShiftRepairAction.Undo, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("synthetic")]
    [InlineData("demo")]
    public void songs_the_timing_checks_never_look_at_are_left_alone(string kind)
    {
        var song = ShiftedSong(1, offsetSeconds: 63.8, owner: kind == "demo" ? WellKnownUsers.DemoId : null);
        if (kind == "deleted") song.DeletedAtUtc = DateTime.UtcNow;
        if (kind == "synthetic") song.IsSynthetic = true;

        Assert.Equal(LyricsShiftRepairAction.Skip, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public void reverting_to_a_blank_lrc_is_refused()
    {
        var song = ShiftedSong(1, offsetSeconds: 10);

        Assert.Throws<ArgumentException>(() => song.RevertLyricsSyncOffset(" "));
    }

    [Fact]
    public void an_lrclib_entry_is_the_original_only_if_shifting_it_reproduces_the_stored_lines()
    {
        var clamped = ShiftedSong(1, offsetSeconds: -45);
        var offset = clamped.LyricsSyncOffsetMs!.Value;

        var forward = ShiftedSong(2, offsetSeconds: 20);

        Assert.Equal(ShiftMatch.Exact, LyricsProbeShiftRepair.MatchShift(OriginalFromLrclib, forward.SyncedLyrics!, 20000));
        Assert.Equal(ShiftMatch.ClampedLinesUnconfirmed, LyricsProbeShiftRepair.MatchShift(OriginalFromLrclib, clamped.SyncedLyrics!, offset));
        Assert.Equal(ShiftMatch.None, LyricsProbeShiftRepair.MatchShift(Original.Replace("chorus", "refrain"), clamped.SyncedLyrics!, offset));
        Assert.Equal(ShiftMatch.None, LyricsProbeShiftRepair.MatchShift(Original, clamped.SyncedLyrics!, offset + 1000));
        Assert.Equal(ShiftMatch.None, LyricsProbeShiftRepair.MatchShift(Original + "\n[03:01.00]extra", clamped.SyncedLyrics!, offset));
        // A line after the clamp that moved: the entry was edited where the stored lyrics can show it.
        Assert.Equal(ShiftMatch.None, LyricsProbeShiftRepair.MatchShift(Original.Replace("[01:15.99]", "[01:17.00]"), clamped.SyncedLyrics!, offset));
    }

    [Fact]
    public async Task an_entry_whose_clamped_lines_cannot_be_checked_is_adopted_and_the_report_says_so()
    {
        // -30 s pushed the intro and the first verse before 0:00. An entry whose intro was since moved from
        // 0:00.50 to 0:25 clamps to the same 0:00, so the stored lyrics cannot tell the two apart.
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: -30));
        await db.SaveChangesAsync();
        var edited = Original.Replace("[00:00.50]intro", "[00:25.00]intro");

        var report = await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(edited))), apply: true);

        var song = Assert.Single(report.Songs);
        Assert.Equal(LyricsShiftRepairOutcome.Replaced, song.Outcome);
        Assert.Contains("cannot confirm", song.Reason);
        Assert.Equal(1, report.Summary.Reasons.Where(r => r.Key.Contains("cannot confirm")).Sum(r => r.Value));
    }

    [Fact]
    public async Task an_entry_none_of_whose_lines_survived_the_clamp_is_not_used()
    {
        // -179 s clamped every line, so nothing in the stored lyrics shows when any of them was sung.
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: -179));
        await db.SaveChangesAsync();
        var before = Snapshot((await Reload(db))[1]);

        var report = await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(Original))), apply: true);

        Assert.Equal(LyricsShiftRepairOutcome.NeedsAttention, Assert.Single(report.Songs).Outcome);
        Assert.Equal(before, Snapshot((await Reload(db))[1]));
    }

    // --- The shift's own time ---

    [Fact]
    public void a_shift_records_when_it_happened_and_a_later_verdict_keeps_that_time()
    {
        var song = ShiftedSong(1, offsetSeconds: 20);
        var shiftedAt = song.LyricsSyncShiftedAtUtc;

        song.ApplyLyricsSyncVerdict(LyricsSyncStatus.Suspect, "free check");

        Assert.NotNull(shiftedAt);
        Assert.Equal(shiftedAt, song.LyricsSyncShiftedAtUtc);
        Assert.Equal(20000, song.LyricsSyncOffsetMs);
    }

    [Fact]
    public void a_shift_records_its_probe_version_and_a_shift_added_to_it_keeps_the_oldest()
    {
        var song = NewSong(1);

        song.ApplyLyricsSyncOffset("[00:20.50]intro", 20000, 0.9, probeVersion: 2);
        Assert.Equal(2, song.LyricsSyncShiftProbeVersion);
        song.ApplyLyricsSyncOffset("[00:21.50]intro", 1000, 0.9, probeVersion: 1);
        Assert.Equal(1, song.LyricsSyncShiftProbeVersion);
        song.ApplyLyricsSyncOffset("[00:22.50]intro", 1000, 0.9, probeVersion: 3);
        Assert.Equal(1, song.LyricsSyncShiftProbeVersion);

        // An offset from before the version was recorded holds a shift of unknown version, whatever is added to it.
        song.LyricsSyncShiftProbeVersion = null;
        song.ApplyLyricsSyncOffset("[00:23.50]intro", 1000, 0.9, probeVersion: 2);
        Assert.Null(song.LyricsSyncShiftProbeVersion);

        song.ResetLyricsSyncCheck();
        Assert.Null(song.LyricsSyncShiftProbeVersion);
    }

    [Theory]
    [InlineData(Fresh, null)]
    [InlineData(null, "plain words only")]
    public void new_official_lyrics_clear_the_timing_verdict_and_offset_of_the_old_ones(string? synced, string? plain)
    {
        var song = ShiftedSong(1, offsetSeconds: 20);

        song.SetOfficialLyricsText(synced, plain);

        Assert.Equal(LyricsSyncStatus.NotChecked, song.LyricsSyncStatus);
        Assert.Null(song.LyricsSyncOffsetMs);
        Assert.Null(song.LyricsSyncShiftedAtUtc);
        Assert.Equal(0, song.LyricsSyncProbeAttempts);
    }

    // --- Running it over the database ---

    [Fact]
    public async Task the_repair_takes_back_the_unsound_probes_shifts_and_queues_them_for_a_new_check()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            ShiftedSong(1, offsetSeconds: 63.8),
            ShiftedSong(2, offsetSeconds: -45),
            ShiftedSong(3, offsetSeconds: 2.5, probeVersion: LyricsProbeShiftRepair.FirstSoundProbeVersion),
            ShiftedSong(4, offsetSeconds: 10, legacy: true));
        var ok = NewSong(5);
        ok.ApplyLyricsSyncVerdict(LyricsSyncStatus.Ok, null);
        db.Songs.Add(ok);
        await db.SaveChangesAsync();
        var lrclib = new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(OriginalFromLrclib)));

        var dryRun = await Run(db, lrclib, apply: false);
        AssertUnchanged(db, 1, 2, 3, 4);
        var applied = await Run(db, lrclib, apply: true);

        Assert.Equivalent(dryRun.Summary, applied.Summary);
        Assert.Equal(3, applied.Summary.Total);
        Assert.Equal(2, applied.Summary.Undone);
        Assert.Equal(1, applied.Summary.Replaced);
        Assert.Equal(1, applied.Summary.Offset30To60s);
        Assert.Equal(1, applied.Summary.Offset60sOrMore);
        Assert.Equal(1, applied.Summary.RunsPastTrackEnd);

        var songs = await Reload(db);
        Assert.Equal(Original, songs[1].SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.NotChecked, songs[1].LyricsSyncStatus);
        Assert.Null(songs[1].LyricsSyncOffsetMs);
        Assert.Null(songs[1].LyricsSyncShiftedAtUtc);
        Assert.Null(songs[1].LyricsSyncShiftProbeVersion);
        Assert.Equal(0, songs[1].LyricsSyncProbeAttempts);
        Assert.Equal(LyricsProvenance.Human, songs[1].LyricsProvenance);
        Assert.Contains(1, await db.Songs.IgnoreQueryFilters().WhereDueForFreeTimingCheck().Select(s => s.Id).ToListAsync());

        // The original entry, word for word, and nothing else about the song's lyrics moved.
        Assert.Equal(OriginalFromLrclib, songs[2].SyncedLyrics);
        Assert.Equal(Plain, songs[2].PlainLyrics);
        Assert.Equal(LyricsStatus.Fetched, songs[2].LyricsStatus);
        Assert.Equal(LyricsSyncStatus.NotChecked, songs[2].LyricsSyncStatus);
        // Asked once by the dry run, which reports what LRCLIB would give, and once by the real run.
        Assert.Equal([102, 102], lrclib.Calls);

        // The fixed probe's shift stays.
        Assert.Equal(LyricsSyncStatus.Corrected, songs[3].LyricsSyncStatus);
        Assert.Equal(Original, songs[4].SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.Ok, songs[5].LyricsSyncStatus);
    }

    [Theory]
    [InlineData(LyricsSyncStatus.Ok)]
    [InlineData(LyricsSyncStatus.Suspect)]
    public async Task an_old_shift_verified_since_is_still_taken_back(LyricsSyncStatus verdict)
    {
        await using var db = CreateDbContext();
        var song = ShiftedSong(1, offsetSeconds: 2.5);
        song.ApplyLyricsSyncVerdict(verdict, "free check");
        song.LyricsSyncCheckedAtUtc = ShiftTime.AddDays(1);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var report = await Run(db, new FakeLrcLib(), apply: true);

        Assert.Equal(1, report.Summary.Undone);
        Assert.Equal(Original, (await Reload(db))[1].SyncedLyrics);
    }

    [Fact]
    public async Task an_lrclib_miss_leaves_the_song_exactly_as_it_was_and_reports_it()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: -45));
        await db.SaveChangesAsync();
        var before = Snapshot((await Reload(db))[1]);

        var report = await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(null)), apply: true);

        Assert.Equal(1, report.Summary.NeedsAttention);
        Assert.Equal(LyricsShiftRepairOutcome.NeedsAttention, Assert.Single(report.Songs).Outcome);
        Assert.Equal(before, Snapshot((await Reload(db))[1]));
    }

    [Fact]
    public async Task an_lrclib_entry_edited_since_is_not_used()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: -45));
        await db.SaveChangesAsync();
        var before = Snapshot((await Reload(db))[1]);

        var report = await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(Original.Replace("verse one", "verse 1")))), apply: true);

        Assert.Equal(1, report.Summary.NeedsAttention);
        Assert.Equal(before, Snapshot((await Reload(db))[1]));
    }

    [Fact]
    public async Task a_rate_limit_is_waited_out_as_lrclib_asks()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: -45));
        await db.SaveChangesAsync();
        var refusals = 1;
        var lrclib = new FakeLrcLib(_ => refusals-- > 0
            ? throw new LrcLibRateLimitedException(TimeSpan.FromSeconds(7))
            : Task.FromResult<LyricsResult?>(Entry(Original)));
        var waits = new List<TimeSpan>();

        var report = await Run(db, lrclib, apply: true, waits: waits);

        Assert.Equal(1, report.Summary.Replaced);
        Assert.Equal([TimeSpan.FromSeconds(7)], waits);
    }

    [Fact]
    public async Task requests_to_lrclib_are_spaced_out()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(ShiftedSong(1, offsetSeconds: -45), ShiftedSong(2, offsetSeconds: -45));
        await db.SaveChangesAsync();
        var waits = new List<TimeSpan>();

        await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(Original))), apply: false,
            waits: waits, interval: TimeSpan.FromHours(1));

        var wait = Assert.Single(waits);
        Assert.InRange(wait, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task a_lasting_rate_limit_stops_the_asking_and_a_later_run_picks_the_rest_up()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(ShiftedSong(1, offsetSeconds: -45), ShiftedSong(2, offsetSeconds: -45), ShiftedSong(3, offsetSeconds: -45));
        await db.SaveChangesAsync();
        var limited = new FakeLrcLib(_ => throw new LrcLibRateLimitedException(null));
        var waits = new List<TimeSpan>();

        var first = await Run(db, limited, apply: true, waits: waits);

        Assert.Equal(3, first.Summary.NeedsAttention);
        // Asked about the first song four times (waiting a minute, unasked, after each refusal), then no more.
        Assert.Equal([101, 101, 101, 101], limited.Calls);
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(60), 3), waits);
        Assert.All((await Reload(db)).Values, s => Assert.NotNull(s.LyricsSyncOffsetMs));

        var second = await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(Original))), apply: true);

        Assert.Equal(3, second.Summary.Replaced);
        Assert.All((await Reload(db)).Values, s => Assert.Equal(Original, s.SyncedLyrics));
    }

    [Fact]
    public async Task an_lrclib_error_is_reported_and_the_run_carries_on()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(ShiftedSong(1, offsetSeconds: -45), ShiftedSong(2, offsetSeconds: -45));
        await db.SaveChangesAsync();
        var lrclib = new FakeLrcLib(id => id == 101
            ? throw new HttpRequestException("boom", null, HttpStatusCode.InternalServerError)
            : Task.FromResult<LyricsResult?>(Entry(Original)));

        var report = await Run(db, lrclib, apply: true);

        Assert.Equal(1, report.Summary.NeedsAttention);
        Assert.Equal(1, report.Summary.Replaced);
    }

    [Fact]
    public async Task running_the_repair_twice_changes_nothing_the_second_time()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: 63.8));
        await db.SaveChangesAsync();

        await Run(db, new FakeLrcLib(), apply: true);
        var second = await Run(db, new FakeLrcLib(), apply: true);

        Assert.Equal(0, second.Summary.Total);
        Assert.Equal(Original, (await Reload(db))[1].SyncedLyrics);
    }

    [Fact]
    public async Task an_unrecorded_shift_is_not_undone_onto_lyrics_that_replaced_it()
        => await AssertLegacyShiftUnderReplacedLyricsIsKept(CreateDbContext());

    [PostgresFact]
    public async Task an_unrecorded_shift_is_not_undone_onto_lyrics_that_replaced_it_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await AssertLegacyShiftUnderReplacedLyricsIsKept(database.NewContext());
    }

    /// <summary>
    /// Sol's case: an old shift, then other lyrics stored without clearing its offset, then a verify. Undoing
    /// the offset would pull the new lyrics' 0:35 to 0:15; the LRCLIB entry for them does not reproduce the
    /// stored lines once shifted, so the song is left as it is.
    /// </summary>
    private static async Task AssertLegacyShiftUnderReplacedLyricsIsKept(MusicHoarderDbContext db)
    {
        await using var _ = db;
        db.Songs.Add(LegacyShiftUnderReplacedLyrics());
        await db.SaveChangesAsync();
        var before = Snapshot((await Reload(db))[1]);

        var report = await Run(db, new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(Replacement))), apply: true);

        Assert.Equal(LyricsShiftRepairOutcome.NeedsAttention, Assert.Single(report.Songs).Outcome);
        Assert.Equal(before, Snapshot((await Reload(db))[1]));
    }

    // --- Other writers ---

    [Fact]
    public async Task lyrics_saved_while_the_repair_runs_are_not_overwritten()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = CreateDbContext(name: name);
        await using var other = CreateDbContext(name: name);
        await AssertLaterWritesSurvive(db, other);
    }

    [PostgresFact]
    public async Task lyrics_saved_while_the_repair_runs_are_not_overwritten_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        await using var other = database.NewContext();
        await AssertLaterWritesSurvive(db, other);
    }

    /// <summary>
    /// While the repair asks LRCLIB about song 1, another writer stores new lyrics on song 1, sets song 2's LRC
    /// without clearing its offset (the way the sync ingest used to), deletes song 3 outright, soft-deletes song
    /// 4, points song 5 at another LRCLIB entry and probes song 6 again. All six were read before that, so writing
    /// the repair from what was read would put old lyrics back or repair a song the plan no longer fits.
    /// </summary>
    private static async Task AssertLaterWritesSurvive(MusicHoarderDbContext db, MusicHoarderDbContext other)
    {
        db.Songs.AddRange(
            ShiftedSong(1, offsetSeconds: -45),
            ShiftedSong(2, offsetSeconds: 63.8),
            ShiftedSong(3, offsetSeconds: 63.8),
            ShiftedSong(4, offsetSeconds: 63.8),
            ShiftedSong(5, offsetSeconds: -45),
            ShiftedSong(6, offsetSeconds: 63.8));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var written = false;
        var lrclib = new FakeLrcLib(async _ =>
        {
            if (!written)
            {
                written = true;
                var songs = await other.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
                songs[0].ApplyLyricsResult(Fresh, "new words", instrumental: false, lrclibId: 999, lrclibDuration: 190);
                songs[1].SyncedLyrics = "[01:10.00]" + Fresh;
                other.Songs.Remove(songs[2]);
                songs[3].DeletedAtUtc = DateTime.UtcNow;
                songs[4].LrclibId = "555";
                songs[5].RecordLyricsSyncProbeAttempt();
                songs[5].ApplyLyricsSyncVerdict(LyricsSyncStatus.Ok, null);
                await other.SaveChangesAsync();
            }
            return Entry(Original);
        });

        var report = await Run(db, lrclib, apply: true);

        Assert.All(report.Songs, s => Assert.Equal(LyricsShiftRepairOutcome.ChangedDuringRun, s.Outcome));
        var after = await Reload(db);
        Assert.Equal(Fresh, after[1].SyncedLyrics);
        Assert.Equal("[01:10.00]" + Fresh, after[2].SyncedLyrics);
        Assert.False(after.ContainsKey(3));
        Assert.All(new[] { after[4], after[5], after[6] }, s => Assert.NotNull(s.LyricsSyncOffsetMs));
    }

    [Fact]
    public async Task a_timing_verdict_about_lyrics_that_changed_meanwhile_is_not_saved()
    {
        // The sweep or the verify button read the song, then the repair (or anything else) replaced its LRC
        // while the probe listened. Saving would put the old probe's offset on the new lines.
        var name = Guid.NewGuid().ToString("N");
        await using var db = CreateDbContext(name: name);
        await using var other = CreateDbContext(name: name);
        db.Songs.Add(NewSong(1));
        await db.SaveChangesAsync();
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();
        var checkedLrc = song.SyncedLyrics;

        var theirs = await other.Songs.IgnoreQueryFilters().SingleAsync();
        theirs.RevertLyricsSyncOffset(Fresh);
        await other.SaveChangesAsync();

        var saved = await LyricsTimingCheckService.SaveTimingVerdictAsync(
            db, song, checkedLrc,
            new LyricsTimingVerdict(LyricsSyncStatus.Suspect, "too long"),
            new LyricsProbeResult(LyricsSyncStatus.Corrected, null, 20, 0.9, SpentBudget: true),
            new LyricsTimingOptions(), CancellationToken.None);

        Assert.False(saved);
        var after = (await Reload(db))[1];
        Assert.Equal(Fresh, after.SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.NotChecked, after.LyricsSyncStatus);
        Assert.Null(after.LyricsSyncOffsetMs);
    }

    [Fact]
    public async Task a_timing_verdict_about_a_song_deleted_meanwhile_is_not_saved()
    {
        var name = Guid.NewGuid().ToString("N");
        await AssertVerdictOnDeletedSongIsRefused(CreateDbContext(name: name), CreateDbContext(name: name));
    }

    [PostgresFact]
    public async Task a_timing_verdict_about_a_song_deleted_meanwhile_is_not_saved_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await AssertVerdictOnDeletedSongIsRefused(database.NewContext(), database.NewContext());
    }

    /// <summary>Song 1 is deleted outright and song 2 soft-deleted while their timing is checked.</summary>
    private static async Task AssertVerdictOnDeletedSongIsRefused(MusicHoarderDbContext db, MusicHoarderDbContext other)
    {
        await using var _ = db;
        await using var __ = other;
        db.Songs.AddRange(NewSong(1), NewSong(2));
        await db.SaveChangesAsync();
        var songs = await db.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();

        var theirs = await other.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
        other.Songs.Remove(theirs[0]);
        theirs[1].DeletedAtUtc = DateTime.UtcNow;
        await other.SaveChangesAsync();

        foreach (var song in songs)
        {
            var saved = await LyricsTimingCheckService.SaveTimingVerdictAsync(
                db, song, song.SyncedLyrics, new LyricsTimingVerdict(LyricsSyncStatus.Plausible, null), null,
                new LyricsTimingOptions(), CancellationToken.None);
            Assert.False(saved);
        }
        var after = await Reload(db);
        Assert.False(after.ContainsKey(1));
        Assert.Equal(LyricsSyncStatus.NotChecked, after[2].LyricsSyncStatus);
    }

    [Fact]
    public async Task a_timing_verdict_about_the_current_lyrics_is_saved()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(NewSong(1));
        await db.SaveChangesAsync();
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();

        var saved = await LyricsTimingCheckService.SaveTimingVerdictAsync(
            db, song, song.SyncedLyrics, new LyricsTimingVerdict(LyricsSyncStatus.Plausible, null), null,
            new LyricsTimingOptions(), CancellationToken.None);

        Assert.True(saved);
        Assert.Equal(LyricsSyncStatus.Plausible, (await Reload(db))[1].LyricsSyncStatus);
    }

    // --- Built files ---

    [Fact]
    public async Task an_undone_built_song_is_retagged_in_place_and_the_dry_run_says_so()
    {
        await using var db = CreateDbContext(folderModeAutoBuild: true);
        var song = ShiftedSong(1, offsetSeconds: 63.8);
        song.MarkBuildDone("/dest/Artist/Song 1.flac");
        var builtAt = song.LibraryBuiltAtUtc;
        var friends = ShiftedSong(2, offsetSeconds: 63.8, owner: TestUsers.FriendId);
        friends.MarkBuildDone("/dest/Friend/Song 2.flac");
        db.Songs.AddRange(song, friends);
        await db.SaveChangesAsync();

        var dryRun = await Run(db, new FakeLrcLib(), apply: false, retagBuiltFiles: true);
        var applied = await Run(db, new FakeLrcLib(), apply: true, retagBuiltFiles: true);

        Assert.Equal(1, dryRun.Summary.RetagsQueued);
        Assert.Equal(1, applied.Summary.RetagsQueued);
        var after = await Reload(db);
        Assert.Equal(LibraryBuildStatus.Pending, after[1].LibraryBuildStatus);
        Assert.Equal("/dest/Artist/Song 1.flac", after[1].DestinationPath);
        Assert.Equal(after[1].DestinationPath, after[1].PreviousDestinationPath);
        Assert.Equal(builtAt, after[1].LibraryBuiltAtUtc);
        // Another account's row never builds in a folder library, so it is not taken off Done.
        Assert.Equal(LibraryBuildStatus.Done, after[2].LibraryBuildStatus);
        Assert.Equal("/dest/Friend/Song 2.flac", after[2].DestinationPath);
    }

    [Fact]
    public async Task a_song_the_builder_is_writing_is_left_for_a_later_run()
    {
        // The builder already holds the old lyrics and marks the song Done when it has written them, so a repair
        // now would never reach the file. Once it is Done, a rerun repairs it and queues the re-tag.
        await using var db = CreateDbContext(folderModeAutoBuild: true);
        var song = ShiftedSong(1, offsetSeconds: 63.8);
        song.MarkCopied();
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var report = await Run(db, new FakeLrcLib(), apply: true, retagBuiltFiles: true);

        Assert.Equal(LyricsShiftRepairOutcome.Skipped, Assert.Single(report.Songs).Outcome);
        Assert.Contains("being built", report.Songs[0].Reason);
        Assert.NotNull((await Reload(db))[1].LyricsSyncOffsetMs);
    }

    [Theory]
    [InlineData(StorageMode.Folders, true, true)]
    [InlineData(StorageMode.Folders, false, false)]
    [InlineData(StorageMode.Hosted, true, false)]
    public void built_files_are_retagged_only_where_the_rebuild_interceptor_would_rebuild_them(
        StorageMode mode, bool autoStart, bool expected)
    {
        var options = new MusicEnricherOptions { StorageMode = mode, AutoStartPipeline = autoStart };

        Assert.Equal(expected, LyricsProbeShiftRepair.RetagsBuiltFiles(options));
    }

    [Fact]
    public async Task without_retagging_a_built_song_stays_built()
    {
        await using var db = CreateDbContext();
        var song = ShiftedSong(1, offsetSeconds: 63.8);
        song.MarkBuildDone("/dest/Artist/Song 1.flac");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var report = await Run(db, new FakeLrcLib(), apply: true, retagBuiltFiles: false);

        Assert.Equal(0, report.Summary.RetagsQueued);
        Assert.Equal(LibraryBuildStatus.Done, (await Reload(db))[1].LibraryBuildStatus);
    }

    // --- The command ---

    [Theory]
    [InlineData("--shifted-before", "2026-12-09T12:00:00")]
    [InlineData("--apply", "--force")]
    [InlineData("--report")]
    public void the_command_refuses_arguments_it_does_not_know(params string[] arguments)
    {
        var output = new StringWriter();

        Assert.False(LyricsProbeShiftRepairCommand.TryParse([LyricsProbeShiftRepairCommand.Verb, .. arguments], output, out _));
        Assert.Contains("usage:", output.ToString());
    }

    [Fact]
    public void the_command_reads_its_arguments()
    {
        Assert.True(LyricsProbeShiftRepairCommand.TryParse(
            [LyricsProbeShiftRepairCommand.Verb, "--report", "/tmp/r.json", "--apply"], TextWriter.Null, out var parsed));
        Assert.Equal(new LyricsProbeShiftRepairCommand.Arguments(Apply: true, ReportPath: "/tmp/r.json"), parsed);
        Assert.True(LyricsProbeShiftRepairCommand.TryParse([LyricsProbeShiftRepairCommand.Verb], TextWriter.Null, out var dryRun));
        Assert.False(dryRun.Apply);
    }

    [Fact]
    public async Task the_command_will_not_apply_the_repair_while_this_build_runs_the_probe_it_repairs()
    {
        // The songs it queues for a new check would be shifted again by the same probe.
        var name = Guid.NewGuid().ToString("N");
        await using (var db = CreateDbContext(name: name))
        {
            db.Songs.Add(ShiftedSong(1, offsetSeconds: 63.8));
            await db.SaveChangesAsync();
        }
        await using var services = CommandServices(name);
        var output = new StringWriter();

        var refused = await LyricsProbeShiftRepairCommand.RunAsync(
            services, new(Apply: true, ReportPath: null), output, CancellationToken.None, probeShiftVersion: 1);
        var dryRun = await LyricsProbeShiftRepairCommand.RunAsync(
            services, new(Apply: false, ReportPath: null), output, CancellationToken.None, probeShiftVersion: 1);
        await using (var db = CreateDbContext(name: name))
            Assert.Equal(63800, (await Reload(db))[1].LyricsSyncOffsetMs);
        var applied = await LyricsProbeShiftRepairCommand.RunAsync(
            services, new(Apply: true, ReportPath: null), output, CancellationToken.None,
            probeShiftVersion: LyricsProbeShiftRepair.FirstSoundProbeVersion);

        Assert.Equal(3, refused);
        Assert.Contains("refusing to --apply", output.ToString());
        Assert.Equal(0, dryRun);
        Assert.Equal(0, applied);
        await using (var db = CreateDbContext(name: name))
            Assert.Equal(Original, (await Reload(db))[1].SyncedLyrics);
    }

    [Fact]
    public async Task this_builds_probe_lets_the_repair_apply_and_its_own_shifts_are_kept()
    {
        // This build's probe proves a shift before making it, so the repair may run here, and a shift this
        // probe writes is not one the repair takes back.
        var name = Guid.NewGuid().ToString("N");
        await using (var db = CreateDbContext(name: name))
        {
            db.Songs.Add(ShiftedSong(1, offsetSeconds: 63.8));
            db.Songs.Add(ShiftedSong(2, offsetSeconds: 15, probeVersion: LyricsTimingProbe.ShiftVersion));
            await db.SaveChangesAsync();
        }
        await using var services = CommandServices(name);
        var output = new StringWriter();

        var applied = await LyricsProbeShiftRepairCommand.RunAsync(
            services, new(Apply: true, ReportPath: null), output, CancellationToken.None);

        Assert.Equal(0, applied);
        Assert.DoesNotContain("refusing to --apply", output.ToString());
        await using (var db = CreateDbContext(name: name))
        {
            var songs = await Reload(db);
            Assert.Equal(Original, songs[1].SyncedLyrics);
            Assert.Equal(15000, songs[2].LyricsSyncOffsetMs);
        }
    }

    [Fact]
    public async Task a_stopped_run_keeps_what_it_did_and_reports_it_is_incomplete()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(ShiftedSong(1, offsetSeconds: -45), ShiftedSong(2, offsetSeconds: -45), ShiftedSong(3, offsetSeconds: 63.8));
        await db.SaveChangesAsync();
        using var stop = new CancellationTokenSource();
        var lrclib = new FakeLrcLib(id =>
        {
            if (id == 102)
                stop.Cancel();
            return Task.FromResult<LyricsResult?>(Entry(Original));
        });

        var report = await Run(db, lrclib, apply: true, ct: stop.Token);

        Assert.False(report.Complete);
        Assert.Equal(3, report.InScope);
        Assert.Equal(LyricsShiftRepairOutcome.Replaced, Assert.Single(report.Songs).Outcome);
        var after = await Reload(db);
        Assert.Equal(Original, after[1].SyncedLyrics);
        Assert.NotNull(after[2].LyricsSyncOffsetMs);
        Assert.NotNull(after[3].LyricsSyncOffsetMs);
    }

    // --- Helpers ---

    /// <param name="waits">Collects every wait the repair asks for, none of which is actually waited.</param>
    private static Task<LyricsShiftRepairReport> Run(
        MusicHoarderDbContext db, FakeLrcLib lrclib, bool apply, bool retagBuiltFiles = false,
        List<TimeSpan>? waits = null, TimeSpan? interval = null, CancellationToken ct = default)
        => LyricsProbeShiftRepair.RunAsync(
            db, lrclib, apply, retagBuiltFiles, ct,
            new LrclibPacing(interval ?? TimeSpan.Zero, (wait, _) =>
            {
                waits?.Add(wait);
                return Task.CompletedTask;
            }));

    private static async Task<Dictionary<int, SongMetadata>> Reload(MusicHoarderDbContext db)
    {
        db.ChangeTracker.Clear();
        return await db.Songs.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(s => s.Id);
    }

    private static void AssertUnchanged(MusicHoarderDbContext db, params int[] ids)
    {
        foreach (var id in ids)
            Assert.NotNull(db.Songs.IgnoreQueryFilters().AsNoTracking().Single(s => s.Id == id).LyricsSyncOffsetMs);
    }

    private static object Snapshot(SongMetadata s) => new
    {
        s.SyncedLyrics, s.PlainLyrics, s.LyricsStatus, s.LyricsSyncStatus, s.LyricsSyncOffsetMs,
        s.LyricsSyncShiftedAtUtc, s.LyricsSyncProbeAttempts, s.LrclibId, s.LibraryBuildStatus,
    };

    private static LyricsResult Entry(string synced) => new(synced, Plain, false, 101, 190);

    /// <summary>
    /// A song holding <see cref="Original"/>, shifted by the probe's own code path: by the unsound probe unless
    /// <paramref name="probeVersion"/> says otherwise, or <paramref name="legacy"/>, before the shift's time and
    /// version were recorded.
    /// </summary>
    private static SongMetadata ShiftedSong(
        int id, double offsetSeconds, int probeVersion = 1, bool legacy = false, Guid? owner = null)
    {
        var song = NewSong(id, owner);
        song.RecordLyricsSyncProbeAttempt();
        LyricsTimingCheckService.ApplyProbeResult(
            song,
            new LyricsProbeResult(LyricsSyncStatus.Corrected, null, offsetSeconds, 0.9, SpentBudget: true),
            new LyricsTimingOptions());
        Assert.Equal(LyricsSyncStatus.Corrected, song.LyricsSyncStatus);
        song.LyricsSyncCheckedAtUtc = ShiftTime;
        song.LyricsSyncShiftedAtUtc = legacy ? null : ShiftTime;
        song.LyricsSyncShiftProbeVersion = legacy ? null : probeVersion;
        song.LyricsTextChangedAtUtc = ShiftTime.AddDays(-30);
        return song;
    }

    private const string Replacement = "[00:35.00]replacement words\n[00:50.00]more of them";

    /// <summary>
    /// A +20 s shift from before its time was recorded, then lyrics that replaced it without clearing the offset
    /// (how the sync ingest stored them), then a verify that refreshed the verdict.
    /// </summary>
    private static SongMetadata LegacyShiftUnderReplacedLyrics()
    {
        var song = ShiftedSong(1, offsetSeconds: 20, legacy: true);
        song.SyncedLyrics = Replacement;
        song.LrclibId = "777";
        song.LyricsTextChangedAtUtc = song.LyricsSyncCheckedAtUtc!.Value.AddHours(1);
        song.ApplyLyricsSyncVerdict(LyricsSyncStatus.Ok, null);
        song.LyricsSyncCheckedAtUtc = song.LyricsTextChangedAtUtc.Value.AddHours(1);
        return song;
    }

    private static SongMetadata NewSong(int id, Guid? owner = null)
    {
        var song = new SongMetadata
        {
            Id = id,
            OwnerUserId = owner ?? WellKnownUsers.OwnerId,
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
        song.ApplyLyricsResult(Original, Plain, instrumental: false, lrclibId: 100 + id, lrclibDuration: 190);
        return song;
    }

    /// <param name="folderModeAutoBuild">Registers the rebuild interceptor as a folder-mode, auto-building instance runs it.</param>
    private static MusicHoarderDbContext CreateDbContext(bool folderModeAutoBuild = false, string? name = null)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString("N"));
        if (folderModeAutoBuild)
        {
            options.AddInterceptors(new RebuildOnMetadataChangeInterceptor(new StaticOptionsMonitor<MusicEnricherOptions>(
                new MusicEnricherOptions
                {
                    SourceDirectory = "/src",
                    DestinationDirectory = "/dest",
                    AutoStartPipeline = true,
                    StorageMode = StorageMode.Folders,
                })));
        }
        return new MusicHoarderDbContext(options.Options);
    }

    /// <summary>What the command resolves, over the named in-memory database, with LRCLIB answering the original.</summary>
    private static ServiceProvider CommandServices(string name)
    {
        var services = new ServiceCollection();
        services.AddDbContext<MusicHoarderDbContext>(o => o.UseInMemoryDatabase(name));
        services.AddSingleton<ILrcLibEntryReader>(new FakeLrcLib(_ => Task.FromResult<LyricsResult?>(Entry(Original))));
        services.AddSingleton<IOptionsMonitor<MusicEnricherOptions>>(new StaticOptionsMonitor<MusicEnricherOptions>(
            new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dest", StorageMode = StorageMode.Hosted }));
        return services.BuildServiceProvider();
    }

    private sealed class FakeLrcLib(Func<int, Task<LyricsResult?>>? handler = null) : ILrcLibEntryReader
    {
        public List<int> Calls { get; } = [];

        public Task<LyricsResult?> GetEntryAsync(int lrclibId, CancellationToken ct = default)
        {
            Calls.Add(lrclibId);
            return handler is null ? throw new InvalidOperationException("LRCLIB was not expected to be asked") : handler(lrclibId);
        }
    }
}
