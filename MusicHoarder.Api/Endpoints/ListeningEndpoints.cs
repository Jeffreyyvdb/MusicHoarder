using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// The caller's listening stats. Every read goes through the per-user query filter on
/// <see cref="ListeningEvent"/>, so admin, demo and members each see only their own plays and the
/// route needs no capability: it is a GET that returns nothing of anyone else's.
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

    internal static Task<IResult> GetStats(
        MusicHoarderDbContext db, CancellationToken ct, string? range = "4w", int utcOffsetMinutes = 0) =>
        GetStatsAt(db, DateTime.UtcNow, ct, range, utcOffsetMinutes);

    internal static async Task<IResult> GetStatsAt(
        MusicHoarderDbContext db, DateTime now, CancellationToken ct, string? range = "4w", int utcOffsetMinutes = 0)
    {
        if (!ListeningRanges.TryParse(range, out var parsed))
            return Results.BadRequest(new { error = "range must be one of 4w, 6m, 1y, all" });

        var offset = TimeSpan.FromMinutes(utcOffsetMinutes);
        if (offset > MaxOffset) offset = MaxOffset;
        if (offset < -MaxOffset) offset = -MaxOffset;

        if (!db.Database.IsRelational())
            return Results.Ok(await ReadStatsAsync(db, now, parsed, offset, ct));

        // The stats come from several queries. One snapshot keeps a play recorded between two of them
        // from showing up in a total and not in the rows beside it. Under EnableRetryOnFailure a
        // transaction has to go through the execution strategy.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var stats = await ReadStatsAsync(db, now, parsed, offset, ct);
            await tx.CommitAsync(ct);
            return Results.Ok(stats);
        });
    }

    private static async Task<ListeningStats> ReadStatsAsync(
        MusicHoarderDbContext db, DateTime now, ListeningRange parsed, TimeSpan offset, CancellationToken ct)
    {
        var from = parsed.FromUtc(now);
        var artistCache = new ArtistCreditCache();

        var first = await db.ListeningEvents.AsNoTracking()
            .MinAsync(e => (DateTime?)e.PlayedAtUtc, ct);

        ListeningStatsCalculator.RollupComputationResult computed;
        if (first is null)
        {
            computed = ListeningStatsCalculator.ComputeFromRollups(
                [],
                [],
                null,
                new Dictionary<int, TrackMetadataSnapshot>(),
                null,
                [],
                parsed,
                now,
                offset,
                null,
                artistCache);
        }
        else
        {
            var recent = await db.ListeningEvents.AsNoTracking()
                .OrderByDescending(e => e.PlayedAtUtc).ThenByDescending(e => e.Id)
                .Take(ListeningStatsCalculator.RecentLimit)
                .Select(e => new RecentStream(e.SongId, e.Title, e.Artist, e.Album, e.PlayedAtUtc))
                .ToListAsync(ct);

            var inRange = db.ListeningEvents.AsNoTracking();
            if (from is { } start)
                inRange = inRange.Where(e => e.PlayedAtUtc >= start);

            var playRollups = await inRange
                .GroupBy(e => new { e.SongId, e.Artist, e.AlbumArtist, e.Album, e.Genre })
                .Select(g => new PlayMetadataRollup(
                    g.Key.SongId,
                    g.Key.Artist,
                    g.Key.AlbumArtist,
                    g.Key.Album,
                    g.Key.Genre,
                    g.Count(),
                    g.Sum(e => (long?)e.DurationSeconds) ?? 0L,
                    g.Max(e => e.PlayedAtUtc)))
                .ToListAsync(ct);

            if (playRollups.Count == 0)
            {
                computed = ListeningStatsCalculator.ComputeFromRollups(
                    [],
                    [],
                    null,
                    new Dictionary<int, TrackMetadataSnapshot>(),
                    null,
                    recent,
                    parsed,
                    now,
                    offset,
                    first,
                    artistCache);
            }
            else
            {
                var localHourBuckets = await inRange
                    .GroupBy(e => new
                    {
                        LocalDate = (e.PlayedAtUtc + offset).Date,
                        LocalHour = (e.PlayedAtUtc + offset).Hour,
                    })
                    .Select(g => new LocalHourBucket(
                        g.Key.LocalDate,
                        g.Key.LocalHour,
                        g.Count(),
                        g.Sum(e => (long?)e.DurationSeconds) ?? 0L))
                    .ToListAsync(ct);

                var mostRepeated = await inRange
                    .GroupBy(e => new
                    {
                        e.SongId,
                        LocalDate = (e.PlayedAtUtc + offset).Date,
                    })
                    .Where(g => g.Count() >= 2)
                    .OrderByDescending(g => g.Count())
                    .ThenByDescending(g => g.Key.LocalDate)
                    .Select(g => new RepeatedDayRollup(
                        g.Key.SongId,
                        g.Key.LocalDate,
                        g.Count(),
                        g.Max(e => e.PlayedAtUtc)))
                    .FirstOrDefaultAsync(ct);

                var topTrackKeys = ListeningStatsCalculator.SelectTopTrackKeys(playRollups);
                var metadataPairs = new List<(int SongId, DateTime Timestamp)>(topTrackKeys.Count + 1);
                metadataPairs.AddRange(topTrackKeys);
                if (mostRepeated is not null && !metadataPairs.Contains((mostRepeated.SongId, mostRepeated.LatestPlayedAtUtc)))
                    metadataPairs.Add((mostRepeated.SongId, mostRepeated.LatestPlayedAtUtc));

                var metadataByPair = await FetchPlayMetadataAsync(inRange, metadataPairs, ct);

                var topTrackMeta = new Dictionary<int, TrackMetadataSnapshot>(topTrackKeys.Count);
                foreach (var key in topTrackKeys)
                {
                    if (metadataByPair.TryGetValue(key, out var snap))
                        topTrackMeta[key.SongId] = snap;
                }

                TrackMetadataSnapshot? mostRepeatedMeta = null;
                if (mostRepeated is not null)
                    metadataByPair.TryGetValue((mostRepeated.SongId, mostRepeated.LatestPlayedAtUtc), out mostRepeatedMeta);

                computed = ListeningStatsCalculator.ComputeFromRollups(
                    playRollups,
                    localHourBuckets,
                    mostRepeated,
                    topTrackMeta,
                    mostRepeatedMeta,
                    recent,
                    parsed,
                    now,
                    offset,
                    first,
                    artistCache);
            }
        }

        var skipQuery = db.SongSkips.AsNoTracking();
        if (from is { } since)
            skipQuery = skipQuery.Where(s => s.SkippedAtUtc >= since);

        var totalSkips = await skipQuery.CountAsync(ct);
        if (totalSkips == 0)
            return computed.Stats;

        var topSkippedSongs = await skipQuery
            .GroupBy(s => s.SongId)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Max(s => s.SkippedAtUtc))
            .ThenBy(g => g.Key)
            .Take(SkipStatsCalculator.TopTracksLimit)
            .Select(g => new TopSkippedSongRollup(
                g.Key,
                g.Count(),
                g.Max(s => s.SkippedAtUtc)))
            .ToListAsync(ct);

        var topSkipSongIds = topSkippedSongs.Select(s => s.SongId).ToArray();
        var topSkipPositions = await skipQuery
            .Where(s => topSkipSongIds.Contains(s.SongId) && s.PositionSeconds != null)
            .Select(s => new SkipPositionRow(s.SongId, s.PositionSeconds!.Value))
            .ToListAsync(ct);

        var skipMetadataPairs = topSkippedSongs
            .Select(s => (s.SongId, s.LatestSkippedAtUtc))
            .ToList();
        var skipMetaByPair = await FetchSkipMetadataAsync(skipQuery, skipMetadataPairs, ct);
        var topSkipMeta = new Dictionary<int, TrackMetadataSnapshot>(topSkippedSongs.Count);
        foreach (var song in topSkippedSongs)
        {
            if (skipMetaByPair.TryGetValue((song.SongId, song.LatestSkippedAtUtc), out var snap))
                topSkipMeta[song.SongId] = snap;
        }

        var skipArtistRollups = await skipQuery
            .Where(s => s.Artist != null)
            .GroupBy(s => s.Artist!)
            .Select(g => new SkipArtistRollup(
                g.Key,
                g.Count(),
                g.Max(s => s.SkippedAtUtc)))
            .ToListAsync(ct);

        var skipStats = SkipStatsCalculator.ComputeFromRollups(
            totalSkips,
            topSkippedSongs,
            topSkipPositions,
            topSkipMeta,
            skipArtistRollups,
            computed.PlaysBySong,
            computed.PlaysByArtist,
            artistCache);

        return computed.Stats with { Skips = skipStats };
    }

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

    private static async Task<Dictionary<(int SongId, DateTime Timestamp), TrackMetadataSnapshot>> FetchPlayMetadataAsync(
        IQueryable<ListeningEvent> inRange,
        List<(int SongId, DateTime Timestamp)> pairs,
        CancellationToken ct)
    {
        if (pairs.Count == 0)
            return [];

        var predicate = BuildSongTimestampPredicate<ListeningEvent>(
            nameof(ListeningEvent.SongId), nameof(ListeningEvent.PlayedAtUtc), pairs);

        var rows = await inRange
            .Where(predicate)
            .OrderByDescending(e => e.Id)
            .Select(e => new { e.SongId, e.PlayedAtUtc, e.Title, e.Artist, e.Album })
            .ToListAsync(ct);

        var result = new Dictionary<(int SongId, DateTime Timestamp), TrackMetadataSnapshot>(pairs.Count);
        foreach (var row in rows)
            result.TryAdd((row.SongId, row.PlayedAtUtc), new TrackMetadataSnapshot(row.SongId, row.Title, row.Artist, row.Album));
        return result;
    }

    private static async Task<Dictionary<(int SongId, DateTime Timestamp), TrackMetadataSnapshot>> FetchSkipMetadataAsync(
        IQueryable<SongSkip> skipQuery,
        List<(int SongId, DateTime Timestamp)> pairs,
        CancellationToken ct)
    {
        if (pairs.Count == 0)
            return [];

        var predicate = BuildSongTimestampPredicate<SongSkip>(
            nameof(SongSkip.SongId), nameof(SongSkip.SkippedAtUtc), pairs);

        var rows = await skipQuery
            .Where(predicate)
            .OrderByDescending(s => s.Id)
            .Select(s => new { s.SongId, s.SkippedAtUtc, s.Title, s.Artist, s.Album })
            .ToListAsync(ct);

        var result = new Dictionary<(int SongId, DateTime Timestamp), TrackMetadataSnapshot>(pairs.Count);
        foreach (var row in rows)
            result.TryAdd((row.SongId, row.SkippedAtUtc), new TrackMetadataSnapshot(row.SongId, row.Title, row.Artist, row.Album));
        return result;
    }

    private sealed class SongTimestampParam(int songId, DateTime timestamp)
    {
        public int SongId { get; } = songId;
        public DateTime Timestamp { get; } = timestamp;
    }

    private static Expression<Func<T, bool>> BuildSongTimestampPredicate<T>(
        string songIdProperty,
        string timestampProperty,
        IReadOnlyList<(int SongId, DateTime Timestamp)> pairs)
    {
        var param = Expression.Parameter(typeof(T), "x");
        var songIdMember = Expression.Property(param, songIdProperty);
        var tsMember = Expression.Property(param, timestampProperty);

        Expression? body = null;
        foreach (var (songId, timestamp) in pairs)
        {
            var box = Expression.Constant(new SongTimestampParam(songId, timestamp));
            var match = Expression.AndAlso(
                Expression.Equal(songIdMember, Expression.Property(box, nameof(SongTimestampParam.SongId))),
                Expression.Equal(tsMember, Expression.Property(box, nameof(SongTimestampParam.Timestamp))));
            body = body is null ? match : Expression.OrElse(body, match);
        }

        return Expression.Lambda<Func<T, bool>>(body!, param);
    }
}
