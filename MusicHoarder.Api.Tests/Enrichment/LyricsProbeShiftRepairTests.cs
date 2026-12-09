using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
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

    private const string Fresh = "[00:04.25]new words\n[00:24.50]from somewhere else";

    // --- What one song gets ---

    [Fact]
    public void a_forward_shift_onto_a_later_chorus_is_taken_back_exactly()
    {
        var song = ShiftedSong(1, offsetSeconds: 63.8);

        var plan = LyricsProbeShiftRepair.Plan(song);
        LyricsProbeShiftRepair.Apply(song, plan, retagBuiltFiles: false);

        Assert.Equal(LyricsShiftRepairAction.Undo, plan.Action);
        Assert.Equal(Original, song.SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.NotChecked, song.LyricsSyncStatus);
        Assert.Null(song.LyricsSyncOffsetMs);
    }

    [Fact]
    public void an_offset_finer_than_the_lrc_clock_comes_back_within_one_centisecond()
    {
        // The probe shifts by its measured double but records whole milliseconds, and the LRC keeps
        // centiseconds, so the way back can land one tick off.
        var song = ShiftedSong(1, offsetSeconds: 47.12349);

        LyricsProbeShiftRepair.Apply(song, LyricsProbeShiftRepair.Plan(song), retagBuiltFiles: false);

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
        LyricsProbeShiftRepair.Apply(song, plan, retagBuiltFiles: false);

        Assert.Equal(LyricsShiftRepairAction.Undo, plan.Action);
        Assert.Equal(Original, song.SyncedLyrics);
    }

    [Fact]
    public void a_backward_shift_that_clamped_lines_is_refetched_and_shows_its_lyrics_until_then()
    {
        // -45s pushed the intro, the first verse and the first chorus to 0:00; their times are gone.
        var song = ShiftedSong(1, offsetSeconds: -45);
        var shifted = song.SyncedLyrics;

        var plan = LyricsProbeShiftRepair.Plan(song);
        LyricsProbeShiftRepair.Apply(song, plan, retagBuiltFiles: false);

        Assert.Equal(LyricsShiftRepairAction.Refetch, plan.Action);
        Assert.True(song.IsReadyForLyricsFetch);
        Assert.Equal(shifted, song.SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.NotChecked, song.LyricsSyncStatus);
        Assert.Null(song.LyricsSyncOffsetMs);
    }

    [Fact]
    public void a_song_probed_twice_is_refetched_because_an_earlier_shift_may_have_clamped()
    {
        var song = ShiftedSong(1, offsetSeconds: 20);
        song.RecordLyricsSyncProbeAttempt();

        Assert.Equal(LyricsShiftRepairAction.Refetch, LyricsProbeShiftRepair.Plan(song).Action);
    }

    [Fact]
    public void a_clamped_song_the_backfill_would_not_fetch_is_left_alone()
    {
        var song = ShiftedSong(1, offsetSeconds: -45);
        song.EnrichmentStatus = EnrichmentStatus.Failed;

        Assert.Equal(LyricsShiftRepairAction.Skip, LyricsProbeShiftRepair.Plan(song).Action);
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
    public void lyrics_that_changed_after_the_verdict_are_left_alone()
    {
        var song = ShiftedSong(1, offsetSeconds: -0.4);
        song.LyricsTextChangedAtUtc = song.LyricsSyncCheckedAtUtc!.Value.AddMinutes(1);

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

    // --- Lyrics replaced from elsewhere drop the verdict about the old ones ---

    [Theory]
    [InlineData(Fresh, null)]
    [InlineData(null, "plain words only")]
    public void new_official_lyrics_clear_the_timing_verdict_and_offset_of_the_old_ones(string? synced, string? plain)
    {
        var song = ShiftedSong(1, offsetSeconds: 20);

        song.SetOfficialLyricsText(synced, plain);

        Assert.Equal(LyricsSyncStatus.NotChecked, song.LyricsSyncStatus);
        Assert.Null(song.LyricsSyncOffsetMs);
        Assert.Equal(0, song.LyricsSyncProbeAttempts);
    }

    // --- Running it over the database ---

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
        var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: false, CancellationToken.None);

        Assert.Equivalent(dryRun, summary);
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
        Assert.Contains(2, await db.Songs.IgnoreQueryFilters().WhereReadyForLyricsFetch().Select(s => s.Id).ToListAsync());

        Assert.Equal(LyricsSyncStatus.Corrected, songs[3].LyricsSyncStatus);
        Assert.Equal(afterFixLrc, songs[3].SyncedLyrics);
        Assert.Equal(LyricsSyncStatus.Ok, songs[4].LyricsSyncStatus);
    }

    [Theory]
    [InlineData(LyricsSyncStatus.Ok)]
    [InlineData(LyricsSyncStatus.Suspect)]
    public async Task a_shift_whose_verdict_the_verify_button_overwrote_is_still_taken_back(LyricsSyncStatus verdict)
    {
        await using var db = CreateDbContext();
        var song = ShiftedSong(1, offsetSeconds: 2.5);
        song.ApplyLyricsSyncVerdict(verdict, "free check");
        song.LyricsSyncCheckedAtUtc = Cutoff.AddHours(-1);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: false, CancellationToken.None);

        Assert.Equal(1, summary.Undo);
        db.ChangeTracker.Clear();
        Assert.Equal(Original, (await db.Songs.IgnoreQueryFilters().SingleAsync()).SyncedLyrics);
    }

    [Fact]
    public async Task running_the_repair_twice_changes_nothing_the_second_time()
    {
        await using var db = CreateDbContext();
        db.Songs.Add(ShiftedSong(1, offsetSeconds: 63.8));
        await db.SaveChangesAsync();

        await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: false, CancellationToken.None);
        var second = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: false, CancellationToken.None);

        Assert.Equal(0, second.Total);
        Assert.Equal(Original, (await db.Songs.IgnoreQueryFilters().SingleAsync()).SyncedLyrics);
    }

    [Fact]
    public async Task lyrics_saved_after_the_selection_are_not_overwritten()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = CreateDbContext(name: name);
        await using var other = CreateDbContext(name: name);
        await AssertLaterLyricsSurvive(db, () => other);
    }

    [PostgresFact]
    public async Task lyrics_saved_after_the_selection_are_not_overwritten_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.NewContext();
        var others = new List<MusicHoarderDbContext>();
        try
        {
            await AssertLaterLyricsSurvive(db, () =>
            {
                var other = database.NewContext();
                others.Add(other);
                return other;
            });
        }
        finally
        {
            foreach (var other in others)
                await other.DisposeAsync();
        }
    }

    /// <summary>
    /// Another writer stores new lyrics between the repair's selection and its write. The repair's context still
    /// tracks the song as it was selected, so planning from that copy and saving would put the old LRC back.
    /// </summary>
    private static async Task AssertLaterLyricsSurvive(MusicHoarderDbContext db, Func<MusicHoarderDbContext> otherWriter)
    {
        db.Songs.Add(ShiftedSong(1, offsetSeconds: 63.8));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var ids = await db.Songs.IgnoreQueryFilters().WhereShiftedBefore(Cutoff).Select(s => s.Id).ToListAsync();
        var selected = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == 1);

        var other = otherWriter();
        var theirs = await other.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == 1);
        theirs.ApplyLyricsResult(Fresh, "new words", instrumental: false, lrclibId: 999, lrclibDuration: 190);
        await other.SaveChangesAsync();

        await LyricsProbeShiftRepair.ApplyAsync(db, ids, Cutoff, retagBuiltFiles: false, CancellationToken.None);

        db.ChangeTracker.Clear();
        Assert.Equal(Fresh, (await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == selected.Id)).SyncedLyrics);
    }

    // --- Built files ---

    [Fact]
    public async Task an_undone_built_song_is_retagged_in_place_rather_than_rebuilt()
    {
        await using var db = CreateDbContext(folderModeAutoBuild: true);
        var song = ShiftedSong(1, offsetSeconds: 63.8);
        song.MarkBuildDone("/dest/Artist/Song 1.flac");
        var builtAt = song.LibraryBuiltAtUtc;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: true, CancellationToken.None);

        db.ChangeTracker.Clear();
        var saved = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(1, summary.RetagsQueued);
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
        Assert.Equal("/dest/Artist/Song 1.flac", saved.DestinationPath);
        Assert.Equal(saved.DestinationPath, saved.PreviousDestinationPath);
        Assert.Equal(builtAt, saved.LibraryBuiltAtUtc);
    }

    [Fact]
    public async Task a_refetched_built_song_stays_built_until_its_new_lyrics_arrive()
    {
        await using var db = CreateDbContext(folderModeAutoBuild: true);
        var song = ShiftedSong(1, offsetSeconds: -45);
        song.MarkBuildDone("/dest/Artist/Song 1.flac");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: true, CancellationToken.None);

        db.ChangeTracker.Clear();
        var saved = await db.Songs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(LyricsStatus.NotFetched, saved.LyricsStatus);
        Assert.Equal(LibraryBuildStatus.Done, saved.LibraryBuildStatus);
        Assert.Equal("/dest/Artist/Song 1.flac", saved.DestinationPath);
    }

    [Fact]
    public async Task a_hosted_library_queues_no_retag()
    {
        await using var db = CreateDbContext();
        var song = ShiftedSong(1, offsetSeconds: 63.8);
        song.MarkBuildDone("/dest/Artist/Song 1.flac");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, Cutoff, retagBuiltFiles: false, CancellationToken.None);

        db.ChangeTracker.Clear();
        Assert.Equal(0, summary.RetagsQueued);
        Assert.Equal(LibraryBuildStatus.Done, (await db.Songs.IgnoreQueryFilters().SingleAsync()).LibraryBuildStatus);
    }

    /// <summary>A song holding <see cref="Original"/>, shifted by the probe's own code path.</summary>
    private static SongMetadata ShiftedSong(int id, double offsetSeconds, DateTime? checkedAt = null, Guid? owner = null)
    {
        var song = NewSong(id, owner);
        song.RecordLyricsSyncProbeAttempt();
        LyricsTimingCheckService.ApplyProbeResult(
            song,
            new LyricsProbeResult(LyricsSyncStatus.Corrected, null, offsetSeconds, 0.9, SpentBudget: true),
            new LyricsTimingOptions());
        Assert.Equal(LyricsSyncStatus.Corrected, song.LyricsSyncStatus);
        song.LyricsSyncCheckedAtUtc = checkedAt ?? Cutoff.AddDays(-1);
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
        song.ApplyLyricsResult(Original, "intro\nverse one", instrumental: false, lrclibId: 100 + id, lrclibDuration: 190);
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
}
