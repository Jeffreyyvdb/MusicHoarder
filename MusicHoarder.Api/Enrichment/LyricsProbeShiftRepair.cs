using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What the repair does to one song's lyrics.</summary>
public enum LyricsShiftRepairAction
{
    /// <summary>Shift every line back by the recorded offset. Exact to the LRC's centisecond.</summary>
    Undo,

    /// <summary>
    /// The shift cannot be taken back from the stored text, so the song goes back to the lyrics backfill, which
    /// fetches it again. The shifted text stays on show until the new answer replaces it.
    /// </summary>
    Refetch,

    /// <summary>Left alone, for the reason given.</summary>
    Skip,
}

/// <summary>The repair's decision for one song, with the restored LRC when it is an <see cref="LyricsShiftRepairAction.Undo"/>.</summary>
public sealed record LyricsShiftRepairPlan(
    int SongId, LyricsShiftRepairAction Action, int OffsetMs, string? RestoredLrc, string Reason);

/// <summary>Totals for a run, so a dry run and the real one can be compared. Offset buckets count every song in scope.</summary>
public sealed record LyricsShiftRepairSummary(
    int Total,
    int Undo,
    int Refetch,
    int Skipped,
    IReadOnlyDictionary<string, int> Reasons,
    int OffsetUnder2s,
    int Offset2To15s,
    int Offset15To30s,
    int Offset30To60s,
    int Offset60sOrMore,
    int RunsPastTrackEnd,
    int RetagsQueued);

/// <summary>
/// Takes back the shifts the AI timing probe wrote before its Locate step was fixed. That step matched a
/// 30-second transcript against the whole LRC, and in a song with a repeated chorus it could pick the wrong
/// repeat and report the gap between the repeats as the offset. <see cref="LyricsTimingCheckService.ApplyProbeResult"/>
/// then moved every line by it.
///
/// In scope is every song carrying a probe verdict or offset written before the cutoff: a
/// <see cref="LyricsSyncStatus.Corrected"/> verdict, or any verdict with an offset (the "verify timing" button
/// can overwrite the verdict and leave the shifted lines and their offset in place). That probe's corrections
/// cannot be told apart from its mistakes, so all of them are taken back and the song is checked again.
///
/// <see cref="LyricsTimingValidator.ShiftLrc"/> clamps lines it pushes before 0:00, so a negative shift that
/// reached a line lost that line's time; those songs, and songs probed more than once (where an earlier
/// shift may have clamped), are refetched. The original shift also dropped LRC metadata tags and untimed
/// lines, which an undo cannot bring back: it restores the timestamps and words of every timed line.
/// </summary>
public static class LyricsProbeShiftRepair
{
    /// <summary>A line may sit this far before the offset and still be one the shift moved (centisecond rounding).</summary>
    private const double ShiftToleranceSeconds = 0.02;

    /// <summary>Songs with a probe verdict or offset written before <paramref name="checkedBefore"/>. Mirrors <see cref="IsInScope"/>.</summary>
    public static IQueryable<SongMetadata> WhereShiftedBefore(this IQueryable<SongMetadata> query, DateTime checkedBefore)
        => query
            .Where(s => s.LyricsSyncStatus == LyricsSyncStatus.Corrected || s.LyricsSyncOffsetMs != null)
            .Where(s => s.LyricsSyncCheckedAtUtc < checkedBefore);

    private static bool IsInScope(SongMetadata song, DateTime checkedBefore)
        => (song.LyricsSyncStatus == LyricsSyncStatus.Corrected || song.LyricsSyncOffsetMs != null)
            && song.LyricsSyncCheckedAtUtc < checkedBefore;

    public static LyricsShiftRepairPlan Plan(SongMetadata song)
    {
        var offsetMs = song.LyricsSyncOffsetMs ?? 0;
        var lines = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);

        // The same rows the timing checks and the backfill leave alone.
        if (song.IsDeleted || song.IsSynthetic || song.OwnerUserId == WellKnownUsers.DemoId)
            return Skip("deleted, synthetic or demo song");

        if (lines.Count == 0)
            return Skip("no timed lines");

        // The probe's shift never touches LyricsTextChangedAtUtc, so a later stamp means other lyrics replaced
        // the shifted ones, and the offset describes text that is gone.
        if (song.LyricsTextChangedAtUtc > song.LyricsSyncCheckedAtUtc)
            return Skip("the lyrics changed after the probe's verdict");

        // A forward shift leaves no line before the offset. One that starts earlier was not moved by it.
        if (offsetMs > 0 && lines[0].Start < (offsetMs / 1000d) - ShiftToleranceSeconds)
            return Skip("a line starts before the recorded offset, so these lyrics were not shifted by it");

        if (song.LyricsSyncProbeAttempts > 1)
            return RefetchOrSkip("probed more than once, so an earlier shift may have clamped lines");

        // A line sitting at 0:00 after a backwards shift is one the clamp may have moved: its true time is gone.
        if (offsetMs < 0 && lines[0].Start <= 0)
            return RefetchOrSkip("a backwards shift clamped lines at 0:00");

        var restored = LyricsTimingValidator.ShiftLrc(song.SyncedLyrics, -offsetMs / 1000d)!;
        return new LyricsShiftRepairPlan(song.Id, LyricsShiftRepairAction.Undo, offsetMs, restored, "shifted back by the recorded offset");

        LyricsShiftRepairPlan RefetchOrSkip(string reason)
            => IsRefetchable(song)
                ? new(song.Id, LyricsShiftRepairAction.Refetch, offsetMs, null, reason)
                : Skip(reason + "; cannot be refetched (not matched, or no title or artist)");

        LyricsShiftRepairPlan Skip(string reason)
            => new(song.Id, LyricsShiftRepairAction.Skip, offsetMs, null, reason);
    }

    /// <summary>Whether the backfill sweep would fetch this song once it is back at NotFetched (<see cref="EnrichmentQueries.WhereReadyForLyricsFetch"/>).</summary>
    private static bool IsRefetchable(SongMetadata song)
        => song.EnrichmentStatus is EnrichmentStatus.Matched or EnrichmentStatus.NeedsReview
            && !string.IsNullOrWhiteSpace(song.Title)
            && !string.IsNullOrWhiteSpace(song.Artist);

    /// <summary>
    /// Applies <paramref name="plan"/>. With <paramref name="retagBuiltFiles"/>, a built song whose lyrics changed
    /// is re-tagged in place, in the same save, before <c>RebuildOnMetadataChangeInterceptor</c> would take it out
    /// of the library for a full rebuild. A refetched song changes no tag here; the backfill re-tags it when the
    /// new lyrics land. Returns whether a re-tag was queued.
    /// </summary>
    public static bool Apply(SongMetadata song, LyricsShiftRepairPlan plan, bool retagBuiltFiles)
    {
        switch (plan.Action)
        {
            case LyricsShiftRepairAction.Undo:
                song.RevertLyricsSyncOffset(plan.RestoredLrc!);
                if (retagBuiltFiles && song.LibraryBuildStatus == LibraryBuildStatus.Done)
                {
                    song.RequeueForRetag();
                    return true;
                }
                return false;
            case LyricsShiftRepairAction.Refetch:
                song.QueueLyricsRefetch();
                return false;
            default:
                return false;
        }
    }

    /// <summary>Plans every song in scope. Nothing is written.</summary>
    public static async Task<(LyricsShiftRepairSummary Summary, List<(SongMetadata Song, LyricsShiftRepairPlan Plan)> Plans)> PlanAllAsync(
        MusicHoarderDbContext db, DateTime checkedBefore, CancellationToken ct)
    {
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereShiftedBefore(checkedBefore)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var plans = songs.Select(s => (s, Plan(s))).ToList();
        return (Summarize(plans.Select(p => (p.Item2, RunsPastTrackEnd(p.s))), retagsQueued: 0), plans);
    }

    /// <summary>
    /// Plans and applies every song in scope. Each song is read again under its row lock and planned from what
    /// it holds then, so lyrics another writer saved after the selection are never overwritten with older ones.
    /// </summary>
    public static async Task<LyricsShiftRepairSummary> ApplyAllAsync(
        MusicHoarderDbContext db, DateTime checkedBefore, bool retagBuiltFiles, CancellationToken ct)
    {
        var ids = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereShiftedBefore(checkedBefore)
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .ToListAsync(ct);
        return await ApplyAsync(db, ids, checkedBefore, retagBuiltFiles, ct);
    }

    /// <summary>The write half of <see cref="ApplyAllAsync"/>, for songs selected earlier.</summary>
    internal static async Task<LyricsShiftRepairSummary> ApplyAsync(
        MusicHoarderDbContext db, IReadOnlyList<int> ids, DateTime checkedBefore, bool retagBuiltFiles, CancellationToken ct)
    {
        var plans = new List<(LyricsShiftRepairPlan Plan, bool RunsPastEnd)>();
        var retags = 0;
        foreach (var id in ids)
        {
            var song = await db.Songs.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (song is null)
                continue;

            LyricsShiftRepairPlan? plan = null;
            var runsPastEnd = false;
            await db.UpdateLatestAsync(song, () =>
            {
                if (!IsInScope(song, checkedBefore))
                    return false;
                plan = Plan(song);
                runsPastEnd = RunsPastTrackEnd(song);
                if (plan.Action == LyricsShiftRepairAction.Skip)
                    return false;
                if (Apply(song, plan, retagBuiltFiles))
                    retags++;
                return true;
            }, ct);

            if (plan is not null)
                plans.Add((plan, runsPastEnd));
            db.ChangeTracker.Clear();
        }

        return Summarize(plans, retags);
    }

    private static LyricsShiftRepairSummary Summarize(
        IEnumerable<(LyricsShiftRepairPlan Plan, bool RunsPastEnd)> planned, int retagsQueued)
    {
        var plans = planned.ToList();
        int Within(double fromSeconds, double toSeconds) => plans.Count(p =>
            Math.Abs(p.Plan.OffsetMs) >= fromSeconds * 1000 && Math.Abs(p.Plan.OffsetMs) < toSeconds * 1000);
        int Count(LyricsShiftRepairAction action) => plans.Count(p => p.Plan.Action == action);

        return new LyricsShiftRepairSummary(
            Total: plans.Count,
            Undo: Count(LyricsShiftRepairAction.Undo),
            Refetch: Count(LyricsShiftRepairAction.Refetch),
            Skipped: Count(LyricsShiftRepairAction.Skip),
            Reasons: plans.GroupBy(p => $"{p.Plan.Action}: {p.Plan.Reason}").OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()),
            OffsetUnder2s: Within(0, 2),
            Offset2To15s: Within(2, 15),
            Offset15To30s: Within(15, 30),
            Offset30To60s: Within(30, 60),
            Offset60sOrMore: Within(60, double.PositiveInfinity),
            RunsPastTrackEnd: plans.Count(p => p.RunsPastEnd),
            RetagsQueued: retagsQueued);
    }

    /// <summary>Whether the song's LRC, before the repair, starts a line after the track has ended.</summary>
    private static bool RunsPastTrackEnd(SongMetadata song)
    {
        var duration = song.DurationSeconds is > 0 ? song.DurationSeconds.Value
            : song.DurationMs is > 0 ? song.DurationMs.Value / 1000d
            : (double?)null;
        var lines = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);
        return duration is not null && lines.Count > 0 && lines[^1].Start > duration;
    }
}
