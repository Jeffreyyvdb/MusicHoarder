using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What the repair means to do with one song, decided from the song alone.</summary>
public enum LyricsShiftRepairAction
{
    /// <summary>Shift every line back by the recorded offset. Exact to the LRC's centisecond.</summary>
    Undo,

    /// <summary>The shift cannot be taken back from the stored text, so the original is fetched from LRCLIB.</summary>
    Refetch,

    /// <summary>Left alone, for the reason given.</summary>
    Skip,
}

/// <summary>The repair's decision for one song, with the restored LRC when it is an <see cref="LyricsShiftRepairAction.Undo"/>.</summary>
public sealed record LyricsShiftRepairPlan(
    int SongId, LyricsShiftRepairAction Action, int OffsetMs, string? RestoredLrc, string Reason);

/// <summary>What happened to one song. A dry run reports what would have happened.</summary>
public enum LyricsShiftRepairOutcome
{
    /// <summary>Shifted back by the recorded offset.</summary>
    Undone,

    /// <summary>Replaced by its original LRCLIB entry, which reproduces the stored lines once shifted.</summary>
    Replaced,

    /// <summary>Needs a refetch that did not give a confident answer. The song was not changed.</summary>
    NeedsAttention,

    /// <summary>Out of the repair's reach (see the reason). The song was not changed.</summary>
    Skipped,

    /// <summary>Another writer changed the song after it was read, so it was not changed. A rerun picks it up.</summary>
    ChangedDuringRun,
}

public sealed record LyricsShiftRepairSongReport(
    int SongId, LyricsShiftRepairOutcome Outcome, int OffsetMs, string Reason, bool Retag);

/// <summary>Totals for a run. Offset buckets count every song in scope.</summary>
public sealed record LyricsShiftRepairSummary(
    int Total,
    int Undone,
    int Replaced,
    int NeedsAttention,
    int Skipped,
    int ChangedDuringRun,
    IReadOnlyDictionary<string, int> Reasons,
    int OffsetUnder2s,
    int Offset2To15s,
    int Offset15To30s,
    int Offset30To60s,
    int Offset60sOrMore,
    int RunsPastTrackEnd,
    int RetagsQueued);

/// <summary>
/// How the repair asks LRCLIB: at most one request per <see cref="Interval"/>, and on a rate limit it waits as long
/// as LRCLIB asks (within bounds) and asks again, a few times, before it stops asking for the rest of the run.
/// </summary>
public sealed record LrclibPacing(TimeSpan Interval, Func<TimeSpan, CancellationToken, Task> Delay)
{
    public static LrclibPacing Default { get; } = new(TimeSpan.FromSeconds(1), Task.Delay);
}

/// <param name="InScope">How many songs the run found to look at.</param>
/// <param name="Complete">False when the run was stopped before it had looked at all of them; a rerun does the rest.</param>
public sealed record LyricsShiftRepairReport(
    bool Applied, int InScope, bool Complete, LyricsShiftRepairSummary Summary, IReadOnlyList<LyricsShiftRepairSongReport> Songs);

/// <summary>How an LRCLIB entry compares with the stored lyrics shifted by the recorded offset.</summary>
public enum ShiftMatch
{
    /// <summary>Not the entry the probe shifted, or nothing in the stored lyrics can show it is.</summary>
    None,

    /// <summary>Every line comes back: the same words at the same times.</summary>
    Exact,

    /// <summary>
    /// Every line's words come back, and the times of every line the shift left after 0:00. The lines it pushed
    /// before 0:00 were stored at 0:00, so their times in the entry cannot be checked against anything.
    /// </summary>
    ClampedLinesUnconfirmed,
}

/// <summary>
/// Takes back the shifts the AI timing probe wrote before its Locate step was fixed. That step matched a
/// 30-second transcript against the whole LRC, and in a song with a repeated chorus it could pick the wrong
/// repeat and report the gap between the repeats as the offset. <see cref="LyricsTimingCheckService.ApplyProbeResult"/>
/// then moved every line by it. That probe's corrections cannot be told apart from its mistakes, so every
/// shift it made is taken back and the song goes back to <see cref="LyricsSyncStatus.NotChecked"/>, for the
/// fixed probe to check again.
///
/// In scope is every song still carrying an offset that a probe before <see cref="FirstSoundProbeVersion"/> had a
/// part in, judged by <see cref="SongMetadata.LyricsSyncShiftProbeVersion"/>. A shift from before that column
/// existed has none and is always in scope. The version, not the time, decides, because during the deploy that
/// brings the fixed probe the old and the new one both run.
///
/// <see cref="LyricsTimingValidator.ShiftLrc"/> clamps lines it pushes before 0:00, so a negative shift that
/// reached a line lost that line's time; those songs, and songs probed more than once (where an earlier shift
/// may have clamped), get their original LRCLIB entry back instead. It is used only when shifting it by the
/// recorded offset reproduces the stored lines (see <see cref="MatchShift"/>); otherwise the song is left as it
/// is and reported. The original shift also dropped LRC metadata tags and untimed lines, which an undo cannot
/// bring back: it restores the timestamps and words of every timed line.
///
/// A run is safe to repeat: a repaired song leaves the scope, and one that was not repaired is tried again.
/// </summary>
public static class LyricsProbeShiftRepair
{
    /// <summary>
    /// The first <see cref="LyricsTimingProbe.ShiftVersion"/> whose shifts are kept: the one whose Locate step no
    /// longer picks a chorus repeat by itself. Every shift an earlier version had a part in is taken back.
    /// </summary>
    public const int FirstSoundProbeVersion = 2;

    /// <summary>How far apart two timestamps may be and still be the same line (two rounds of centisecond rounding).</summary>
    private const double SameTimeToleranceSeconds = 0.02;

    /// <summary>Songs carrying an offset that a probe before <see cref="FirstSoundProbeVersion"/> had a part in. Mirrors <see cref="IsInScope"/>.</summary>
    public static IQueryable<SongMetadata> WhereShiftedByUnsoundProbe(this IQueryable<SongMetadata> query)
        => query
            .Where(s => s.LyricsSyncOffsetMs != null)
            .Where(s => s.LyricsSyncShiftProbeVersion == null || s.LyricsSyncShiftProbeVersion < FirstSoundProbeVersion);

    private static bool IsInScope(SongMetadata song)
        => song.LyricsSyncOffsetMs != null
            && (song.LyricsSyncShiftProbeVersion == null || song.LyricsSyncShiftProbeVersion < FirstSoundProbeVersion);

    /// <summary>
    /// Whether a repaired, built file gets re-tagged in place. The same conditions under which
    /// <c>RebuildOnMetadataChangeInterceptor</c> would rebuild it: a folder library that builds on its own. A
    /// hosted library writes no tags into files, and a manual one re-tags only when asked.
    /// </summary>
    public static bool RetagsBuiltFiles(MusicEnricherOptions options)
        => options.StorageMode != StorageMode.Hosted && options.AutoStartPipeline;

    private static bool ShouldRetag(SongMetadata song, bool retagBuiltFiles)
        => retagBuiltFiles
            && song.LibraryBuildStatus == LibraryBuildStatus.Done
            // Folder builds only pick up the library owner's rows, as the interceptor knows.
            && LibraryOwner.Owns(song.OwnerUserId);

    /// <summary>Whether the builder is writing the song's library file right now, from the lyrics it read when it started.</summary>
    private static bool IsBeingBuilt(SongMetadata song)
        => song.LibraryBuildStatus is LibraryBuildStatus.Copied or LibraryBuildStatus.Tagged;

    public static LyricsShiftRepairPlan Plan(SongMetadata song)
    {
        var offsetMs = song.LyricsSyncOffsetMs ?? 0;
        var lines = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);

        // The same rows the timing checks and the lyrics backfill leave alone.
        if (song.IsDeleted || song.IsSynthetic || song.OwnerUserId == WellKnownUsers.DemoId)
            return Skip("deleted, synthetic or demo song");

        if (lines.Count == 0)
            return Skip("no timed lines");

        // The shift never touches LyricsTextChangedAtUtc, so a later stamp means other lyrics replaced the
        // shifted ones and the offset describes text that is gone. A shift from before its time was recorded is
        // dated by its own verdict while that is still the last one; after a later verdict, only that verdict's
        // time is known, and the shift came before it.
        var shiftedAt = song.LyricsSyncShiftedAtUtc
            ?? (song.LyricsSyncStatus == LyricsSyncStatus.Corrected ? song.LyricsSyncCheckedAtUtc : null);
        if (song.LyricsTextChangedAtUtc > (shiftedAt ?? song.LyricsSyncCheckedAtUtc))
            return Skip("the lyrics changed after they were shifted");

        // A forward shift leaves no line before the offset. One that starts earlier was not moved by it.
        if (offsetMs > 0 && lines[0].Start < (offsetMs / 1000d) - SameTimeToleranceSeconds)
            return Skip("a line starts before the recorded offset, so these lyrics were not shifted by it");

        // Without the shift's time, lyrics stored before that later verdict may still have come after the
        // shift. Only an LRCLIB entry that reproduces the stored lines once shifted shows they did not.
        if (shiftedAt is null && song.LyricsTextChangedAtUtc is not null)
            return Refetch("the shift's time is unknown and the lyrics changed before a later verdict");

        if (song.LyricsSyncProbeAttempts > 1)
            return Refetch("probed more than once, so an earlier shift may have clamped lines");

        // Shifting by nothing would only rewrite the LRC, dropping its tags.
        if (offsetMs == 0)
            return Skip("the recorded offset is 0, so no line was moved");

        // A line at 0:00 after a backwards shift is one the clamp may have moved: its true time is gone.
        if (offsetMs < 0 && lines[0].Start <= 0)
            return Refetch("a backwards shift clamped lines at 0:00");

        var restored = LyricsTimingValidator.ShiftLrc(song.SyncedLyrics, -offsetMs / 1000d)!;
        return new LyricsShiftRepairPlan(song.Id, LyricsShiftRepairAction.Undo, offsetMs, restored, "shifted back by the recorded offset");

        LyricsShiftRepairPlan Refetch(string reason) => new(song.Id, LyricsShiftRepairAction.Refetch, offsetMs, null, reason);
        LyricsShiftRepairPlan Skip(string reason) => new(song.Id, LyricsShiftRepairAction.Skip, offsetMs, null, reason);
    }

    /// <summary>
    /// Compares <paramref name="original"/>, shifted by <paramref name="offsetMs"/> the way the probe shifts, with
    /// the lines of <paramref name="shifted"/>: the same words in the same order, at the same times. That is what
    /// makes an LRCLIB entry the text the probe shifted, not a later edit of it or another song's. A line the shift
    /// pushed before 0:00 was stored at 0:00 whatever its time, so it shows only its words; when no line kept its
    /// time, nothing shows the entry is the one that was shifted.
    /// </summary>
    internal static ShiftMatch MatchShift(string original, string shifted, int offsetMs)
    {
        var offset = offsetMs / 1000d;
        List<(double Start, string Text)> expected = [.. LyricsTimingValidator.ParseLrc(original)
            .Select(l => (l.Start + offset, l.Text))
            .OrderBy(l => Math.Max(0, l.Item1)).ThenBy(l => l.Text, StringComparer.Ordinal)];
        List<LrcLine> actual = [.. LyricsTimingValidator.ParseLrc(shifted)
            .OrderBy(l => l.Start).ThenBy(l => l.Text, StringComparer.Ordinal)];
        if (expected.Count == 0 || expected.Count != actual.Count)
            return ShiftMatch.None;

        int kept = 0, clamped = 0;
        foreach (var (e, a) in expected.Zip(actual))
        {
            if (e.Text != a.Text)
                return ShiftMatch.None;
            var wasClamped = e.Start < 0;
            if (Math.Abs(Math.Max(0, e.Start) - a.Start) > SameTimeToleranceSeconds)
                return ShiftMatch.None;
            if (wasClamped)
                clamped++;
            else
                kept++;
        }

        return kept == 0 ? ShiftMatch.None
            : clamped == 0 ? ShiftMatch.Exact
            : ShiftMatch.ClampedLinesUnconfirmed;
    }

    /// <summary>
    /// Repairs every song in scope, or with <paramref name="apply"/> false reports what it would do. LRCLIB is
    /// asked one song at a time, paced by <paramref name="pacing"/>; if it keeps refusing, the asking stops and the
    /// songs left over are reported and picked up by the next run. Cancelling <paramref name="ct"/> stops the run
    /// between songs (a song being written is rolled back) and returns what was done so far.
    /// </summary>
    public static async Task<LyricsShiftRepairReport> RunAsync(
        MusicHoarderDbContext db,
        ILrcLibEntryReader lrclib,
        bool apply,
        bool retagBuiltFiles,
        CancellationToken ct,
        LrclibPacing? pacing = null)
    {
        var asker = new LrclibAsker(lrclib, pacing ?? LrclibPacing.Default);
        var snapshots = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereShiftedByUnsoundProbe()
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var songs = new List<LyricsShiftRepairSongReport>();
        var complete = true;
        foreach (var snapshot in snapshots)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                songs.Add(await RepairAsync(db, asker, snapshot, apply, retagBuiltFiles, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                complete = false;
                break;
            }
        }

        var pastEnd = snapshots.Take(songs.Count).Count(RunsPastTrackEnd);
        return new LyricsShiftRepairReport(apply, snapshots.Count, complete, Summarize(songs, pastEnd), songs);
    }

    private static async Task<LyricsShiftRepairSongReport> RepairAsync(
        MusicHoarderDbContext db, LrclibAsker asker, SongMetadata snapshot, bool apply, bool retagBuiltFiles,
        CancellationToken ct)
    {
        var plan = Plan(snapshot);
        LyricsShiftRepairSongReport Report(LyricsShiftRepairOutcome outcome, string reason, bool retag = false)
            => new(snapshot.Id, outcome, plan.OffsetMs, reason, retag);

        if (plan.Action == LyricsShiftRepairAction.Skip)
            return Report(LyricsShiftRepairOutcome.Skipped, plan.Reason);

        // The builder marks the song built when it is done, with the lyrics it read when it started, and a
        // re-tag queued now would be overwritten by that. Once it is built, a rerun repairs and re-tags it.
        if (retagBuiltFiles && IsBeingBuilt(snapshot))
            return Report(LyricsShiftRepairOutcome.Skipped, "being built into the library; run again once the build is done");

        var restored = plan.RestoredLrc;
        var reason = plan.Reason;
        if (plan.Action == LyricsShiftRepairAction.Refetch)
        {
            if (asker.GaveUp)
                return Report(LyricsShiftRepairOutcome.NeedsAttention, $"{plan.Reason}; not asked: LRCLIB is rate-limiting");

            var (entry, match, missing) = await asker.FetchOriginalAsync(snapshot, ct);
            if (entry is null)
                return Report(LyricsShiftRepairOutcome.NeedsAttention, $"{plan.Reason}; {missing}");
            restored = entry;
            reason = match == ShiftMatch.Exact
                ? $"{plan.Reason}; original fetched from LRCLIB"
                : $"{plan.Reason}; original fetched from LRCLIB, whose times for the lines the shift moved before "
                    + "0:00 the stored lyrics cannot confirm";
        }

        var done = plan.Action == LyricsShiftRepairAction.Undo
            ? LyricsShiftRepairOutcome.Undone
            : LyricsShiftRepairOutcome.Replaced;

        if (!apply)
            return Report(done, reason, ShouldRetag(snapshot, retagBuiltFiles));

        var written = await WriteAsync(db, snapshot, plan, restored!, retagBuiltFiles, ct);
        return written is null
            ? Report(LyricsShiftRepairOutcome.ChangedDuringRun, "changed by another writer after it was read")
            : Report(done, reason, written.Value);
    }

    /// <summary>Asks LRCLIB for original entries, paced, and remembers when it gave up on a rate limit.</summary>
    private sealed class LrclibAsker(ILrcLibEntryReader lrclib, LrclibPacing pacing)
    {
        private const int MaxRateLimitWaits = 3;
        private static readonly TimeSpan DefaultRateLimitWait = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan LongestRateLimitWait = TimeSpan.FromMinutes(5);

        private DateTime _lastAskedUtc = DateTime.MinValue;

        public bool GaveUp { get; private set; }

        /// <summary>The original LRCLIB entry and how well it matches, when it reproduces the stored lines. Otherwise null and why.</summary>
        public async Task<(string? Lrc, ShiftMatch Match, string? Missing)> FetchOriginalAsync(SongMetadata song, CancellationToken ct)
        {
            if (song.LyricsOrigin != LyricsOrigin.Lrclib || !int.TryParse(song.LrclibId, out var lrclibId))
                return Missing("the lyrics did not come from an LRCLIB entry it can fetch");

            LyricsResult? entry;
            for (var waits = 0; ; waits++)
            {
                var wait = _lastAskedUtc + pacing.Interval - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                    await pacing.Delay(wait, ct);
                _lastAskedUtc = DateTime.UtcNow;
                try
                {
                    entry = await lrclib.GetEntryAsync(lrclibId, ct);
                    break;
                }
                catch (LrcLibRateLimitedException ex) when (waits < MaxRateLimitWaits)
                {
                    var asked = ex.RetryAfter ?? DefaultRateLimitWait;
                    await pacing.Delay(asked < TimeSpan.Zero ? TimeSpan.Zero : asked > LongestRateLimitWait ? LongestRateLimitWait : asked, ct);
                }
                catch (LrcLibRateLimitedException)
                {
                    GaveUp = true;
                    return Missing("LRCLIB is rate-limiting");
                }
                catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
                {
                    return Missing($"LRCLIB request failed: {ex.Message}");
                }
            }

            if (string.IsNullOrWhiteSpace(entry?.SyncedLyrics))
                return Missing("LRCLIB no longer has synced lyrics for its entry");

            var match = MatchShift(entry.SyncedLyrics, song.SyncedLyrics!, song.LyricsSyncOffsetMs ?? 0);
            return match == ShiftMatch.None
                ? Missing("its LRCLIB entry does not reproduce the stored lyrics once shifted")
                : (entry.SyncedLyrics, match, null);

            static (string?, ShiftMatch, string?) Missing(string why) => (null, ShiftMatch.None, why);
        }
    }

    /// <summary>
    /// Writes the repair under the song's row lock, provided the song still holds what it was planned from and the
    /// plan still fits it. Returns whether a re-tag was queued, or null when the song changed (or went) in the
    /// meantime. Safe to run again on a retried connection: it reads everything afresh and keeps no state between
    /// attempts.
    /// </summary>
    private static Task<bool?> WriteAsync(
        MusicHoarderDbContext db, SongMetadata planned, LyricsShiftRepairPlan plan, string restored,
        bool retagBuiltFiles, CancellationToken ct)
        => db.WithSongLockedAsync<bool?>(planned.Id, async () =>
        {
            db.ChangeTracker.Clear();
            var song = await db.Songs.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == planned.Id, ct);
            if (song is null
                || !IsInScope(song)
                || song.SyncedLyrics != planned.SyncedLyrics
                || song.LyricsSyncOffsetMs != planned.LyricsSyncOffsetMs
                // Deleted, re-probed, given other lyrics meanwhile: whatever the plan was decided on.
                || Plan(song).Action != plan.Action
                // The entry fetched is the one the snapshot named.
                || (plan.Action == LyricsShiftRepairAction.Refetch
                    && (song.LyricsOrigin != planned.LyricsOrigin || song.LrclibId != planned.LrclibId))
                || (retagBuiltFiles && IsBeingBuilt(song)))
            {
                return null;
            }

            // Decided before the save, while the song is still Done: re-tagging takes it off Done, so the
            // rebuild interceptor leaves it alone.
            var retag = ShouldRetag(song, retagBuiltFiles);
            song.RevertLyricsSyncOffset(restored);
            if (retag)
                song.RequeueForRetag();
            await db.SaveChangesAsync(ct);
            return retag;
        }, ct);

    private static LyricsShiftRepairSummary Summarize(List<LyricsShiftRepairSongReport> songs, int runsPastTrackEnd)
    {
        int Within(double fromSeconds, double toSeconds) => songs.Count(s =>
            Math.Abs(s.OffsetMs) >= fromSeconds * 1000 && Math.Abs(s.OffsetMs) < toSeconds * 1000);
        int Count(LyricsShiftRepairOutcome outcome) => songs.Count(s => s.Outcome == outcome);

        return new LyricsShiftRepairSummary(
            Total: songs.Count,
            Undone: Count(LyricsShiftRepairOutcome.Undone),
            Replaced: Count(LyricsShiftRepairOutcome.Replaced),
            NeedsAttention: Count(LyricsShiftRepairOutcome.NeedsAttention),
            Skipped: Count(LyricsShiftRepairOutcome.Skipped),
            ChangedDuringRun: Count(LyricsShiftRepairOutcome.ChangedDuringRun),
            Reasons: songs.GroupBy(s => $"{s.Outcome}: {s.Reason}").OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count()),
            OffsetUnder2s: Within(0, 2),
            Offset2To15s: Within(2, 15),
            Offset15To30s: Within(15, 30),
            Offset30To60s: Within(30, 60),
            Offset60sOrMore: Within(60, double.PositiveInfinity),
            RunsPastTrackEnd: runsPastTrackEnd,
            RetagsQueued: songs.Count(s => s.Retag));
    }

    /// <summary>Whether the song's stored LRC starts a line after the track has ended.</summary>
    private static bool RunsPastTrackEnd(SongMetadata song)
    {
        var duration = song.DurationSeconds is > 0 ? song.DurationSeconds.Value
            : song.DurationMs is > 0 ? song.DurationMs.Value / 1000d
            : (double?)null;
        var lines = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);
        return duration is not null && lines.Count > 0 && lines[^1].Start > duration;
    }
}
