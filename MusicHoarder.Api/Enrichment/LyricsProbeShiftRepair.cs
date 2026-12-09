using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>What the repair does to one song's lyrics.</summary>
public enum LyricsShiftRepairAction
{
    /// <summary>Shift every line back by the recorded offset. Exact to the LRC's centisecond.</summary>
    Undo,

    /// <summary>
    /// The shift cannot be taken back from the stored text, so the lyrics are cleared for the backfill sweep
    /// to fetch again.
    /// </summary>
    Refetch,
}

/// <summary>The repair's decision for one song, with the restored LRC when it is an <see cref="LyricsShiftRepairAction.Undo"/>.</summary>
public sealed record LyricsShiftRepairPlan(
    int SongId, LyricsShiftRepairAction Action, int OffsetMs, string? RestoredLrc, string Reason);

/// <summary>Totals for a run, so a dry run and the real one can be compared.</summary>
public sealed record LyricsShiftRepairSummary(
    int Total,
    int Undo,
    int Refetch,
    int OffsetUnder2s,
    int Offset2To15s,
    int Offset15To30s,
    int Offset30To60s,
    int Offset60sOrMore,
    int RunsPastTrackEnd);

/// <summary>
/// Takes back the shifts the AI timing probe wrote before its Locate step was fixed. That step matched a
/// 30-second transcript against the whole LRC, and in a song with a repeated chorus it could pick the wrong
/// repeat and report the gap between the repeats as the offset. <see cref="LyricsTimingCheckService.ApplyProbeResult"/>
/// then moved every line by it and marked the song <see cref="LyricsSyncStatus.Corrected"/>.
///
/// Every <see cref="LyricsSyncStatus.Corrected"/> verdict written before the cutoff is taken back, because that
/// probe's verdicts cannot be told apart from its mistakes. Each song goes back to
/// <see cref="LyricsSyncStatus.NotChecked"/>, so the fixed probe checks it again and re-applies any offset that
/// was real.
///
/// <see cref="LyricsTimingValidator.ShiftLrc"/> clamps lines it pushes before 0:00, so a negative shift that
/// reached a line lost that line's time. Those songs, and songs probed more than once (where an earlier shift
/// may have clamped), are refetched instead of shifted back.
/// </summary>
public static class LyricsProbeShiftRepair
{
    /// <summary>The <see cref="LyricsSyncStatus.Corrected"/> songs whose verdict was written before <paramref name="checkedBefore"/>.</summary>
    public static IQueryable<SongMetadata> WhereShiftedBefore(this IQueryable<SongMetadata> query, DateTime checkedBefore)
        => query
            .Where(s => s.LyricsSyncStatus == LyricsSyncStatus.Corrected)
            .Where(s => s.LyricsSyncCheckedAtUtc < checkedBefore);

    public static LyricsShiftRepairPlan Plan(SongMetadata song)
    {
        var offsetMs = song.LyricsSyncOffsetMs ?? 0;

        if (song.LyricsSyncProbeAttempts > 1)
            return Refetch("probed more than once, so an earlier shift may have clamped lines");

        // A line sitting at 0:00 after a backwards shift is one the clamp may have moved: its true time is gone.
        if (offsetMs < 0 && LyricsTimingValidator.ParseLrc(song.SyncedLyrics).Any(l => l.Start <= 0))
            return Refetch("a backwards shift clamped lines at 0:00");

        var restored = LyricsTimingValidator.ShiftLrc(song.SyncedLyrics, -offsetMs / 1000d);
        return restored is null
            ? Refetch("no timed lines to shift back")
            : new LyricsShiftRepairPlan(song.Id, LyricsShiftRepairAction.Undo, offsetMs, restored, "shifted back by the recorded offset");

        LyricsShiftRepairPlan Refetch(string reason)
            => new(song.Id, LyricsShiftRepairAction.Refetch, offsetMs, null, reason);
    }

    public static void Apply(SongMetadata song, LyricsShiftRepairPlan plan)
    {
        if (plan.Action == LyricsShiftRepairAction.Undo)
            song.RevertLyricsSyncOffset(plan.RestoredLrc!);
        else
            song.ResetLyrics();
    }

    /// <summary>Plans every song in scope. Nothing is written.</summary>
    public static async Task<(LyricsShiftRepairSummary Summary, List<(SongMetadata Song, LyricsShiftRepairPlan Plan)> Plans)> PlanAllAsync(
        MusicHoarderDbContext db, DateTime checkedBefore, CancellationToken ct)
    {
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .WhereShiftedBefore(checkedBefore)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var plans = songs.Select(s => (s, Plan(s))).ToList();
        return (Summarize(plans), plans);
    }

    /// <summary>Plans and applies every song in scope, in one save.</summary>
    public static async Task<LyricsShiftRepairSummary> ApplyAllAsync(
        MusicHoarderDbContext db, DateTime checkedBefore, CancellationToken ct)
    {
        var (summary, plans) = await PlanAllAsync(db, checkedBefore, ct);
        foreach (var (song, plan) in plans)
            Apply(song, plan);
        await db.SaveChangesAsync(ct);
        return summary;
    }

    private static LyricsShiftRepairSummary Summarize(List<(SongMetadata Song, LyricsShiftRepairPlan Plan)> plans)
    {
        int Within(double fromSeconds, double toSeconds) => plans.Count(p =>
            Math.Abs(p.Plan.OffsetMs) >= fromSeconds * 1000 && Math.Abs(p.Plan.OffsetMs) < toSeconds * 1000);

        return new LyricsShiftRepairSummary(
            Total: plans.Count,
            Undo: plans.Count(p => p.Plan.Action == LyricsShiftRepairAction.Undo),
            Refetch: plans.Count(p => p.Plan.Action == LyricsShiftRepairAction.Refetch),
            OffsetUnder2s: Within(0, 2),
            Offset2To15s: Within(2, 15),
            Offset15To30s: Within(15, 30),
            Offset30To60s: Within(30, 60),
            Offset60sOrMore: Within(60, double.PositiveInfinity),
            RunsPastTrackEnd: plans.Count(p => RunsPastTrackEnd(p.Song)));
    }

    private static bool RunsPastTrackEnd(SongMetadata song)
    {
        var duration = song.DurationSeconds is > 0 ? song.DurationSeconds.Value
            : song.DurationMs is > 0 ? song.DurationMs.Value / 1000d
            : (double?)null;
        var lines = LyricsTimingValidator.ParseLrc(song.SyncedLyrics);
        return duration is not null && lines.Count > 0 && lines[^1].Start > duration;
    }
}
