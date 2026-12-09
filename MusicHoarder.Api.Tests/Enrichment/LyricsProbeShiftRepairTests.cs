using System.Net;
using Microsoft.EntityFrameworkCore;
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
    private static readonly DateTime Cutoff = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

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

        Assert.True(LyricsProbeShiftRepair.ReproducesShift(OriginalFromLrclib, clamped.SyncedLyrics!, offset));
        Assert.False(LyricsProbeShiftRepair.ReproducesShift(Original.Replace("chorus", "refrain"), clamped.SyncedLyrics!, offset));
        Assert.False(LyricsProbeShiftRepair.ReproducesShift(Original, clamped.SyncedLyrics!, offset + 1000));
        Assert.False(LyricsProbeShiftRepair.ReproducesShift(Original + "\n[03:01.00]extra", clamped.SyncedLyrics!, offset));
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
    public async Task the_repair_takes_back_shifts_from_before_the_cutoff_and_queues_them_for_a_new_check()
    {
        await using var db = CreateDbContext();
        db.Songs.AddRange(
            ShiftedSong(1, offsetSeconds: 63.8),
            ShiftedSong(2, offsetSeconds: -45),
            ShiftedSong(3, offsetSeconds: 2.5, shiftedAt: Cutoff.AddMinutes(5)),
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

        Assert.Equal(LyricsSyncStatus.Corrected, songs[3].LyricsSyncStatus);
        Assert.Equal(Original, songs[4].SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.Ok, songs[5].LyricsSyncStatus);
    }

    [Theory]
    [InlineData(LyricsSyncStatus.Ok)]
    [InlineData(LyricsSyncStatus.Suspect)]
    public async Task an_old_shift_verified_after_the_cutoff_is_still_taken_back(LyricsSyncStatus verdict)
    {
        await using var db = CreateDbContext();
        var song = ShiftedSong(1, offsetSeconds: 2.5);
        song.ApplyLyricsSyncVerdict(verdict, "free check");
        song.LyricsSyncCheckedAtUtc = Cutoff.AddHours(1);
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
    /// without clearing its offset (the way the sync ingest used to) and deletes song 3 outright. All three were
    /// read before that, so writing the repair from what was read would put old lyrics back.
    /// </summary>
    private static async Task AssertLaterWritesSurvive(MusicHoarderDbContext db, MusicHoarderDbContext other)
    {
        db.Songs.AddRange(
            ShiftedSong(1, offsetSeconds: -45),
            ShiftedSong(2, offsetSeconds: 63.8),
            ShiftedSong(3, offsetSeconds: 63.8));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var lrclib = new FakeLrcLib(async _ =>
        {
            var songs = await other.Songs.IgnoreQueryFilters().OrderBy(s => s.Id).ToListAsync();
            songs[0].ApplyLyricsResult(Fresh, "new words", instrumental: false, lrclibId: 999, lrclibDuration: 190);
            songs[1].SyncedLyrics = "[01:10.00]" + Fresh;
            other.Songs.Remove(songs[2]);
            await other.SaveChangesAsync();
            return Entry(Original);
        });

        var report = await Run(db, lrclib, apply: true);

        Assert.All(report.Songs, s => Assert.Equal(LyricsShiftRepairOutcome.ChangedDuringRun, s.Outcome));
        var after = await Reload(db);
        Assert.Equal(Fresh, after[1].SyncedLyrics);
        Assert.Equal("[01:10.00]" + Fresh, after[2].SyncedLyrics);
        Assert.False(after.ContainsKey(3));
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
    public async Task a_timing_verdict_about_the_current_lyrics_is_saved()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(NewSong(1));
        await db.SaveChangesAsync();
        var song = await db.Songs.IgnoreQueryFilters().SingleAsync();

        var saved = await LyricsTimingCheckService.SaveTimingVerdictAsync(
            db, song, song.SyncedLyrics, new LyricsTimingVerdict(LyricsSyncStatus.Ok, null), null,
            new LyricsTimingOptions(), CancellationToken.None);

        Assert.True(saved);
        Assert.Equal(LyricsSyncStatus.Ok, (await Reload(db))[1].LyricsSyncStatus);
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
    [InlineData]
    [InlineData("--apply")]
    [InlineData("--shifted-before", "2026-12-09")]
    [InlineData("--shifted-before", "2026-12-09T12:00:00Z", "--force")]
    public async Task the_command_refuses_arguments_it_cannot_act_on_safely(params string[] arguments)
    {
        var output = new StringWriter();

        var exit = await LyricsProbeShiftRepairCommand.RunAsync(
            null!, [LyricsProbeShiftRepairCommand.Verb, .. arguments], output, CancellationToken.None);

        Assert.Equal(2, exit);
        Assert.Contains("usage:", output.ToString());
    }

    // --- Helpers ---

    /// <param name="waits">Collects every wait the repair asks for, none of which is actually waited.</param>
    private static Task<LyricsShiftRepairReport> Run(
        MusicHoarderDbContext db, FakeLrcLib lrclib, bool apply, bool retagBuiltFiles = false,
        List<TimeSpan>? waits = null, TimeSpan? interval = null)
        => LyricsProbeShiftRepair.RunAsync(
            db, lrclib, Cutoff, apply, retagBuiltFiles, CancellationToken.None,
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

    /// <summary>A song holding <see cref="Original"/>, shifted by the probe's own code path.</summary>
    private static SongMetadata ShiftedSong(
        int id, double offsetSeconds, DateTime? shiftedAt = null, bool legacy = false, Guid? owner = null)
    {
        var song = NewSong(id, owner);
        song.RecordLyricsSyncProbeAttempt();
        LyricsTimingCheckService.ApplyProbeResult(
            song,
            new LyricsProbeResult(LyricsSyncStatus.Corrected, null, offsetSeconds, 0.9, SpentBudget: true),
            new LyricsTimingOptions());
        Assert.Equal(LyricsSyncStatus.Corrected, song.LyricsSyncStatus);
        song.LyricsSyncCheckedAtUtc = shiftedAt ?? Cutoff.AddDays(-1);
        song.LyricsSyncShiftedAtUtc = legacy ? null : song.LyricsSyncCheckedAtUtc;
        song.LyricsTextChangedAtUtc = Cutoff.AddDays(-30);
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
