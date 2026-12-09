using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Admin-run repair for the lyrics the timing probe shifted by mistake (<see cref="LyricsProbeShiftRepair"/>).
/// The GET is the dry run, the POST writes. Both act on every user's songs. <c>checkedBefore</c> is required so
/// that verdicts written by the fixed probe are never taken back: pass the time the fix was deployed.
/// </summary>
public static class LyricsRepairEndpoints
{
    private const int SampleSize = 20;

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

        group.MapPost("", async (MusicHoarderDbContext db, DateTimeOffset checkedBefore, CancellationToken ct) =>
            {
                var summary = await LyricsProbeShiftRepair.ApplyAllAsync(db, checkedBefore.UtcDateTime, ct);
                return Results.Ok(new { checkedBefore = checkedBefore.UtcDateTime, summary });
            })
            .WithName("ApplyLyricsProbeShiftRepair")
            .WithSummary("Shift probe-corrected lyrics back (or clear them for a refetch when the shift lost data) and reset their timing verdict so the probe checks them again.");

        return app;
    }
}
