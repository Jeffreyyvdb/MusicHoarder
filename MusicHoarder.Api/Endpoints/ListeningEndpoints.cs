using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// The caller's listening stats. Every read goes through the per-user query filter on
/// <see cref="ListeningEvent"/>, so admin, demo and members each see only their own plays and the
/// route needs no capability: it is a GET that returns nothing of anyone else's. Reporting skips
/// writes only the caller's own rows, and is gated like a play by <c>MemberWriteGuardMiddleware</c>.
/// </summary>
public static class ListeningEndpoints
{
    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);

    public static IEndpointRouteBuilder MapListeningEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/listening/stats", GetStats).WithName("GetListeningStats");
        app.MapPost("/api/listening/skips", ReportSkips).WithName("ReportListeningSkips");
        return app;
    }

    internal static async Task<IResult> GetStats(
        MusicHoarderDbContext db, CancellationToken ct, string? range = "4w", int utcOffsetMinutes = 0)
    {
        if (!ListeningRanges.TryParse(range, out var parsed))
            return Results.BadRequest(new { error = "range must be one of 4w, 6m, 1y, all" });

        var offset = TimeSpan.FromMinutes(utcOffsetMinutes);
        if (offset > MaxOffset) offset = MaxOffset;
        if (offset < -MaxOffset) offset = -MaxOffset;

        var now = DateTime.UtcNow;
        var from = parsed.FromUtc(now);

        var inRange = db.ListeningEvents.AsNoTracking();
        if (from is { } start)
            inRange = inRange.Where(e => e.PlayedAtUtc >= start);

        var events = await Project(inRange).ToListAsync(ct);

        var recent = await Project(db.ListeningEvents.AsNoTracking()
                .OrderByDescending(e => e.PlayedAtUtc).ThenByDescending(e => e.Id)
                .Take(ListeningStatsCalculator.RecentLimit))
            .ToListAsync(ct);

        var first = await db.ListeningEvents.AsNoTracking()
            .MinAsync(e => (DateTime?)e.PlayedAtUtc, ct);

        var skipQuery = db.SongSkips.AsNoTracking();
        if (from is { } since)
            skipQuery = skipQuery.Where(s => s.SkippedAtUtc >= since);
        var skips = await skipQuery
            .Select(s => new SkipRow(s.SongId, s.SkippedAtUtc, s.PositionSeconds, s.Title, s.Artist, s.Album))
            .ToListAsync(ct);

        var stats = ListeningStatsCalculator.Compute(events, recent, parsed, now, offset, first);
        return Results.Ok(stats with { Skips = SkipStatsCalculator.Compute(skips, events) });
    }

    /// <summary>
    /// Records manual skips the client saw. The same 200 whether or not a song resolved, so song ids
    /// cannot be enumerated through it.
    /// </summary>
    internal static async Task<IResult> ReportSkips(
        SkipBatch batch, MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver,
        ICurrentUserAccessor currentUser, CancellationToken ct)
    {
        var reports = batch.Skips ?? [];
        if (reports.Count > SkipRecorder.MaxBatch)
            return Results.BadRequest(new { error = $"at most {SkipRecorder.MaxBatch} skips per request" });

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var recorded = await SkipRecorder.RecordAsync(db, scope, currentUser.UserId, reports, DateTime.UtcNow, ct);
        return Results.Ok(new SkipsRecorded(recorded));
    }

    private static IQueryable<ListeningEventRow> Project(IQueryable<ListeningEvent> source) =>
        source.Select(e => new ListeningEventRow(
            e.SongId, e.PlayedAtUtc, e.Title, e.Artist, e.AlbumArtist, e.Album, e.Genre, e.DurationSeconds));
}
