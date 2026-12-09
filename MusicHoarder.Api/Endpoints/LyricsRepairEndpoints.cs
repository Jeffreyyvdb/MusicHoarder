using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Admin-run repair for the lyrics the timing probe shifted by mistake (<see cref="LyricsProbeShiftRepair"/>).
/// The GET is the dry run, the POST writes. Both act on every user's songs. <c>checkedBefore</c> is required so
/// that verdicts written by the fixed probe are never taken back: pass a time after the last container running the
/// old probe stopped. CSRF posture matches every other admin POST here: the session cookie is SameSite=Lax, so a
/// cross-site POST arrives without it.
/// </summary>
public static class LyricsRepairEndpoints
{
    private const int SampleSize = 20;

    private const string UndoNote =
        "An undo restores the time and words of every timed line. LRC metadata tags and untimed lines were dropped "
        + "by the original shift and are not brought back; a refetch brings back the whole LRC.";

    public static IEndpointRouteBuilder MapLyricsRepairEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/maintenance/lyrics-probe-shifts").WithTags("Maintenance").RequireAdmin();

        group.MapGet("", async (
                MusicHoarderDbContext db, DateTimeOffset checkedBefore, int? songId, CancellationToken ct) =>
            {
                var (summary, plans) = await LyricsProbeShiftRepair.PlanAllAsync(db, checkedBefore.UtcDateTime, ct);
                var shown = songId is { } id ? plans.Where(p => p.Song.Id == id) : plans.Take(SampleSize);
                return Results.Ok(new
                {
                    checkedBefore = checkedBefore.UtcDateTime,
                    summary,
                    note = UndoNote,
                    samples = shown.Select(p => new
                    {
                        p.Plan.SongId,
                        action = p.Plan.Action.ToString(),
                        p.Plan.OffsetMs,
                        p.Plan.Reason,
                        current = p.Song.SyncedLyrics,
                        restored = p.Plan.RestoredLrc,
                    }),
                });
            })
            .WithName("PreviewLyricsProbeShiftRepair")
            .WithSummary("Dry run: which probe-shifted lyrics the repair would shift back or refetch, with totals per offset size. Pass songId to see one song's before and after.");

        group.MapPost("", async (
                MusicHoarderDbContext db,
                IOptionsMonitor<MusicEnricherOptions> options,
                DateTimeOffset checkedBefore,
                CancellationToken ct) =>
            {
                // A hosted library writes no tags into files, so there is nothing to re-tag (the same reason
                // RebuildOnMetadataChangeInterceptor stays off there).
                var retag = options.CurrentValue.StorageMode != StorageMode.Hosted;
                var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, checkedBefore.UtcDateTime, retag, ct);
                return Results.Ok(new { checkedBefore = checkedBefore.UtcDateTime, summary });
            })
            .WithName("ApplyLyricsProbeShiftRepair")
            .WithSummary("Shift probe-shifted lyrics back (or send them to the lyrics backfill when the shift lost data), reset their timing verdict so the probe checks them again, and re-tag built files in folder mode.");

        return app;
    }
}
