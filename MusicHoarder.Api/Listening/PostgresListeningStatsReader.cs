using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using MusicHoarder.Api.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MusicHoarder.Api.Listening;

/// <summary>
/// PostgreSQL-specific single-pass CTE reader for <c>GET /api/listening/stats</c>.
/// Executes both the <c>ListeningEvents</c> rollup CTE and the <c>SongSkips</c> rollup CTE in a
/// single <see cref="NpgsqlBatch"/> round-trip inside the caller's <c>RepeatableRead</c>
/// transaction, scanning each table's in-range slice at most once.
/// </summary>
internal static class PostgresListeningStatsReader
{
    private const short PlayKindFirstPlay = 1;
    private const short PlayKindRecent = 2;
    private const short PlayKindRollup = 3;
    private const short PlayKindLocalHourBucket = 4;
    private const short PlayKindMostRepeated = 5;
    private const short PlayKindMetadata = 6;

    private const short SkipKindTotal = 1;
    private const short SkipKindTopSong = 2;
    private const short SkipKindPosition = 3;
    private const short SkipKindMetadata = 4;
    private const short SkipKindArtistRollup = 5;

    private static readonly string PlaysSqlScopedWithFrom = BuildPlaysSql(scopedToUser: true, hasFrom: true);
    private static readonly string PlaysSqlScopedAll = BuildPlaysSql(scopedToUser: true, hasFrom: false);
    private static readonly string PlaysSqlUnscopedWithFrom = BuildPlaysSql(scopedToUser: false, hasFrom: true);
    private static readonly string PlaysSqlUnscopedAll = BuildPlaysSql(scopedToUser: false, hasFrom: false);

    private static readonly string SkipsSqlScopedWithFrom = BuildSkipsSql(scopedToUser: true, hasFrom: true);
    private static readonly string SkipsSqlScopedAll = BuildSkipsSql(scopedToUser: true, hasFrom: false);
    private static readonly string SkipsSqlUnscopedWithFrom = BuildSkipsSql(scopedToUser: false, hasFrom: true);
    private static readonly string SkipsSqlUnscopedAll = BuildSkipsSql(scopedToUser: false, hasFrom: false);

    public static async Task<ListeningStats> ReadAsync(
        MusicHoarderDbContext db,
        DateTime now,
        ListeningRange parsed,
        TimeSpan offset,
        CancellationToken ct)
    {
        var from = parsed.FromUtc(now);
        var userId = db.CurrentFilterUserId;
        var scopedToUser = userId.HasValue;
        var hasFrom = from.HasValue;
        var offsetMinutes = (int)offset.TotalMinutes;

        var playsSql = (scopedToUser, hasFrom) switch
        {
            (true, true) => PlaysSqlScopedWithFrom,
            (true, false) => PlaysSqlScopedAll,
            (false, true) => PlaysSqlUnscopedWithFrom,
            (false, false) => PlaysSqlUnscopedAll,
        };

        var skipsSql = (scopedToUser, hasFrom) switch
        {
            (true, true) => SkipsSqlScopedWithFrom,
            (true, false) => SkipsSqlScopedAll,
            (false, true) => SkipsSqlUnscopedWithFrom,
            (false, false) => SkipsSqlUnscopedAll,
        };

        var relationalConnection = db.GetService<IRelationalConnection>();
        var logger = db.GetService<IRelationalCommandDiagnosticsLogger>();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();

        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
            await db.Database.OpenConnectionAsync(ct);

        DateTime? first = null;
        var recentWithId = new List<(long Id, RecentStream Stream)>(ListeningStatsCalculator.RecentLimit);
        var playRollups = new List<PlayMetadataRollup>();
        var localHourBuckets = new List<LocalHourBucket>();
        RepeatedDayRollup? mostRepeated = null;
        var playMetadataByPair = new Dictionary<(int SongId, DateTime Timestamp), TrackMetadataSnapshot>();

        var totalSkips = 0;
        var topSkippedSongs = new List<TopSkippedSongRollup>(SkipStatsCalculator.TopTracksLimit);
        var topSkipPositions = new List<SkipPositionRow>();
        var skipMetaByPair = new Dictionary<(int SongId, DateTime Timestamp), TrackMetadataSnapshot>();
        var skipArtistRollups = new List<SkipArtistRollup>();

        try
        {
            await using var batch = new NpgsqlBatch(connection, transaction);

            var playsBatchCmd = new NpgsqlBatchCommand(playsSql);
            AddPlaysParameters(playsBatchCmd.Parameters, userId, from, offsetMinutes);
            batch.BatchCommands.Add(playsBatchCmd);

            var skipsBatchCmd = new NpgsqlBatchCommand(skipsSql);
            AddSkipsParameters(skipsBatchCmd.Parameters, userId, from);
            batch.BatchCommands.Add(skipsBatchCmd);

            var startTime = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();
            await using var reader = await batch.ExecuteReaderAsync(ct);
            var execDuration = sw.Elapsed;

            // Statement 1: ListeningEvents single-pass CTE result set.
            await using var playsDiagnosticCmd = CreateDiagnosticCommand(connection, transaction, playsSql, userId, from, offsetMinutes);
            var playsCommandId = Guid.NewGuid();
            await logger.CommandReaderExecutedAsync(
                relationalConnection,
                playsDiagnosticCmd,
                playsSql,
                db,
                playsCommandId,
                relationalConnection.ConnectionId,
                reader,
                startTime,
                execDuration,
                CommandSource.FromSqlQuery,
                ct);

            var playsRowsRead = 0;
            while (await reader.ReadAsync(ct))
            {
                playsRowsRead++;
                var kind = reader.GetInt16(0);
                switch (kind)
                {
                    case PlayKindFirstPlay:
                        first = reader.GetDateTime(12);
                        break;

                    case PlayKindRecent:
                        recentWithId.Add((
                            reader.GetInt64(1),
                            new RecentStream(
                                reader.GetInt32(2),
                                reader.GetString(3),
                                reader.IsDBNull(4) ? null : reader.GetString(4),
                                reader.IsDBNull(6) ? null : reader.GetString(6),
                                reader.GetDateTime(12))));
                        break;

                    case PlayKindRollup:
                        playRollups.Add(new PlayMetadataRollup(
                            reader.GetInt32(2),
                            reader.IsDBNull(4) ? null : reader.GetString(4),
                            reader.IsDBNull(5) ? null : reader.GetString(5),
                            reader.IsDBNull(6) ? null : reader.GetString(6),
                            reader.IsDBNull(7) ? null : reader.GetString(7),
                            reader.GetInt32(8),
                            reader.GetInt64(9),
                            reader.GetDateTime(12)));
                        break;

                    case PlayKindLocalHourBucket:
                        localHourBuckets.Add(new LocalHourBucket(
                            reader.GetFieldValue<DateOnly>(10).ToDateTime(TimeOnly.MinValue),
                            reader.GetInt32(11),
                            reader.GetInt32(8),
                            reader.GetInt64(9)));
                        break;

                    case PlayKindMostRepeated:
                        mostRepeated = new RepeatedDayRollup(
                            reader.GetInt32(2),
                            reader.GetFieldValue<DateOnly>(10).ToDateTime(TimeOnly.MinValue),
                            reader.GetInt32(8),
                            reader.GetDateTime(12));
                        break;

                    case PlayKindMetadata:
                        {
                            var songId = reader.GetInt32(2);
                            var playedAt = reader.GetDateTime(12);
                            playMetadataByPair.TryAdd(
                                (songId, playedAt),
                                new TrackMetadataSnapshot(
                                    songId,
                                    reader.GetString(3),
                                    reader.IsDBNull(4) ? null : reader.GetString(4),
                                    reader.IsDBNull(6) ? null : reader.GetString(6)));
                            break;
                        }
                }
            }

            await logger.DataReaderClosingAsync(
                relationalConnection,
                playsDiagnosticCmd,
                reader,
                playsCommandId,
                recordsAffected: reader.RecordsAffected,
                readCount: playsRowsRead,
                startTime);

            // Statement 2: SongSkips single-pass CTE result set.
            if (await reader.NextResultAsync(ct))
            {
                await using var skipsDiagnosticCmd = CreateDiagnosticCommand(connection, transaction, skipsSql, userId, from, offsetMinutes: null);
                var skipsCommandId = Guid.NewGuid();
                var skipsStartTime = DateTimeOffset.UtcNow;
                await logger.CommandReaderExecutedAsync(
                    relationalConnection,
                    skipsDiagnosticCmd,
                    skipsSql,
                    db,
                    skipsCommandId,
                    relationalConnection.ConnectionId,
                    reader,
                    skipsStartTime,
                    TimeSpan.Zero,
                    CommandSource.FromSqlQuery,
                    ct);

                var skipsRowsRead = 0;
                while (await reader.ReadAsync(ct))
                {
                    skipsRowsRead++;
                    var kind = reader.GetInt16(0);
                    switch (kind)
                    {
                        case SkipKindTotal:
                            totalSkips = reader.GetInt32(2);
                            break;

                        case SkipKindTopSong:
                            topSkippedSongs.Add(new TopSkippedSongRollup(
                                reader.GetInt32(1),
                                reader.GetInt32(2),
                                reader.GetDateTime(7)));
                            break;

                        case SkipKindPosition:
                            topSkipPositions.Add(new SkipPositionRow(
                                reader.GetInt32(1),
                                reader.GetDouble(3)));
                            break;

                        case SkipKindMetadata:
                            {
                                var songId = reader.GetInt32(1);
                                var skippedAt = reader.GetDateTime(7);
                                skipMetaByPair.TryAdd(
                                    (songId, skippedAt),
                                    new TrackMetadataSnapshot(
                                        songId,
                                        reader.GetString(4),
                                        reader.IsDBNull(5) ? null : reader.GetString(5),
                                        reader.IsDBNull(6) ? null : reader.GetString(6)));
                                break;
                            }

                        case SkipKindArtistRollup:
                            skipArtistRollups.Add(new SkipArtistRollup(
                                reader.GetString(5),
                                reader.GetInt32(2),
                                reader.GetDateTime(7)));
                            break;
                    }
                }

                await logger.DataReaderClosingAsync(
                    relationalConnection,
                    skipsDiagnosticCmd,
                    reader,
                    skipsCommandId,
                    recordsAffected: reader.RecordsAffected,
                    readCount: skipsRowsRead,
                    skipsStartTime);
            }
        }
        finally
        {
            if (openedHere)
                await db.Database.CloseConnectionAsync();
        }

        // Preserve exact (PlayedAtUtc DESC, Id DESC) order across UNION ALL.
        recentWithId.Sort(static (a, b) =>
        {
            var cmp = b.Stream.PlayedAtUtc.CompareTo(a.Stream.PlayedAtUtc);
            return cmp != 0 ? cmp : b.Id.CompareTo(a.Id);
        });
        var recent = new List<RecentStream>(recentWithId.Count);
        foreach (var item in recentWithId)
            recent.Add(item.Stream);

        var artistCache = new ArtistCreditCache();
        ListeningStatsCalculator.RollupComputationResult computed;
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
            var topTrackKeys = ListeningStatsCalculator.SelectTopTrackKeys(playRollups);
            var topTrackMeta = new Dictionary<int, TrackMetadataSnapshot>(topTrackKeys.Count);
            foreach (var key in topTrackKeys)
            {
                if (playMetadataByPair.TryGetValue(key, out var snap))
                    topTrackMeta[key.SongId] = snap;
            }

            TrackMetadataSnapshot? mostRepeatedMeta = null;
            if (mostRepeated is not null)
                playMetadataByPair.TryGetValue((mostRepeated.SongId, mostRepeated.LatestPlayedAtUtc), out mostRepeatedMeta);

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

        if (totalSkips == 0)
            return computed.Stats;

        // Preserve exact (Skips DESC, LatestSkippedAtUtc DESC, SongId ASC) order across UNION ALL.
        topSkippedSongs.Sort(static (a, b) =>
        {
            var cmp = b.Skips.CompareTo(a.Skips);
            if (cmp != 0) return cmp;
            cmp = b.LatestSkippedAtUtc.CompareTo(a.LatestSkippedAtUtc);
            return cmp != 0 ? cmp : a.SongId.CompareTo(b.SongId);
        });

        var topSkipMeta = new Dictionary<int, TrackMetadataSnapshot>(topSkippedSongs.Count);
        foreach (var song in topSkippedSongs)
        {
            if (skipMetaByPair.TryGetValue((song.SongId, song.LatestSkippedAtUtc), out var snap))
                topSkipMeta[song.SongId] = snap;
        }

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

    private static void AddPlaysParameters(NpgsqlParameterCollection parameters, Guid? userId, DateTime? from, int offsetMinutes)
    {
        if (userId is { } uid)
            parameters.Add(new NpgsqlParameter<Guid>("userId", uid) { NpgsqlDbType = NpgsqlDbType.Uuid });
        if (from is { } start)
            parameters.Add(new NpgsqlParameter<DateTime>("fromUtc", start) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
        parameters.Add(new NpgsqlParameter<int>("offsetMinutes", offsetMinutes) { NpgsqlDbType = NpgsqlDbType.Integer });
    }

    private static void AddSkipsParameters(NpgsqlParameterCollection parameters, Guid? userId, DateTime? from)
    {
        if (userId is { } uid)
            parameters.Add(new NpgsqlParameter<Guid>("userId", uid) { NpgsqlDbType = NpgsqlDbType.Uuid });
        if (from is { } start)
            parameters.Add(new NpgsqlParameter<DateTime>("fromUtc", start) { NpgsqlDbType = NpgsqlDbType.TimestampTz });
    }

    private static NpgsqlCommand CreateDiagnosticCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        Guid? userId,
        DateTime? from,
        int? offsetMinutes)
    {
        var cmd = new NpgsqlCommand(sql, connection, transaction);
        if (offsetMinutes is { } mins)
            AddPlaysParameters(cmd.Parameters, userId, from, mins);
        else
            AddSkipsParameters(cmd.Parameters, userId, from);
        return cmd;
    }

    private static string BuildPlaysSql(bool scopedToUser, bool hasFrom)
    {
        var userWhere = scopedToUser ? """WHERE "UserId" = @userId""" : "";
        var rangeWhere = (scopedToUser, hasFrom) switch
        {
            (true, true) => """WHERE "UserId" = @userId AND "PlayedAtUtc" >= @fromUtc""",
            (true, false) => """WHERE "UserId" = @userId""",
            (false, true) => """WHERE "PlayedAtUtc" >= @fromUtc""",
            (false, false) => "",
        };

        var metadataJoinUserCond = scopedToUser ? """ir."UserId" = @userId AND """ : "";
        var metadataJoinFromCond = hasFrom ? """ir."PlayedAtUtc" >= @fromUtc AND """ : "";

        return $"""
            WITH
            first_play AS (
                SELECT MIN("PlayedAtUtc") AS first_played_at_utc
                FROM "ListeningEvents"
                {userWhere}
            ),
            recent AS (
                SELECT "Id", "SongId", "Title", "Artist", "Album", "PlayedAtUtc"
                FROM "ListeningEvents"
                {userWhere}
                ORDER BY "PlayedAtUtc" DESC, "Id" DESC
                LIMIT {ListeningStatsCalculator.RecentLimit}
            ),
            in_range AS (
                SELECT
                    "SongId",
                    "PlayedAtUtc",
                    "Artist"::text AS "Artist",
                    "AlbumArtist"::text AS "AlbumArtist",
                    "Album"::text AS "Album",
                    "Genre"::text AS "Genre",
                    "DurationSeconds",
                    (("PlayedAtUtc" AT TIME ZONE 'UTC') + make_interval(mins => @offsetMinutes)) AS local_ts
                FROM "ListeningEvents"
                {rangeWhere}
            ),
            in_range_aggs AS MATERIALIZED (
                SELECT
                    GROUPING("Artist", EXTRACT(HOUR FROM local_ts)::int) AS grp,
                    "SongId",
                    "Artist",
                    "AlbumArtist",
                    "Album",
                    "Genre",
                    local_ts::date AS local_date,
                    EXTRACT(HOUR FROM local_ts)::int AS local_hour,
                    COUNT(*)::int AS streams,
                    COALESCE(SUM("DurationSeconds"), 0)::bigint AS seconds,
                    MAX("PlayedAtUtc") AS latest_played_at_utc
                FROM in_range
                GROUP BY GROUPING SETS (
                    ("SongId", "Artist", "AlbumArtist", "Album", "Genre"),
                    (local_ts::date, EXTRACT(HOUR FROM local_ts)::int),
                    ("SongId", local_ts::date)
                )
                HAVING GROUPING("Artist", EXTRACT(HOUR FROM local_ts)::int) <> 3 OR COUNT(*) >= 2
            ),
            play_rollups AS (
                SELECT
                    "SongId",
                    "Artist",
                    "AlbumArtist",
                    "Album",
                    "Genre",
                    streams,
                    seconds,
                    latest_played_at_utc
                FROM in_range_aggs
                WHERE grp = 1
            ),
            local_hour_buckets AS (
                SELECT
                    local_date,
                    local_hour,
                    streams,
                    seconds
                FROM in_range_aggs
                WHERE grp = 2
            ),
            most_repeated AS (
                SELECT
                    "SongId",
                    local_date,
                    streams,
                    latest_played_at_utc
                FROM in_range_aggs
                WHERE grp = 3
                ORDER BY streams DESC, local_date DESC
                LIMIT 1
            ),
            ranked_tracks AS (
                SELECT
                    "SongId",
                    MAX(latest_played_at_utc) AS latest_played_at_utc,
                    RANK() OVER (ORDER BY SUM(streams) DESC, SUM(seconds) DESC, MAX(latest_played_at_utc) DESC) AS rnk
                FROM play_rollups
                GROUP BY "SongId"
            ),
            metadata_targets AS (
                SELECT "SongId", latest_played_at_utc AS target_ts
                FROM ranked_tracks
                WHERE rnk <= {ListeningStatsCalculator.TopTracksLimit}
                UNION
                SELECT "SongId", latest_played_at_utc AS target_ts
                FROM most_repeated
            ),
            play_metadata AS (
                SELECT DISTINCT ON (ir."SongId", ir."PlayedAtUtc")
                    ir."SongId",
                    ir."PlayedAtUtc",
                    ir."Title"::text AS "Title",
                    ir."Artist"::text AS "Artist",
                    ir."Album"::text AS "Album"
                FROM metadata_targets mt
                INNER JOIN "ListeningEvents" ir
                    ON {metadataJoinUserCond}{metadataJoinFromCond}ir."PlayedAtUtc" = mt.target_ts AND ir."SongId" = mt."SongId"
                ORDER BY ir."SongId", ir."PlayedAtUtc", ir."Id" DESC
            )
            SELECT {PlayKindFirstPlay}::smallint, NULL::bigint, NULL::int, NULL::text, NULL::text, NULL::text, NULL::text, NULL::text, NULL::int, NULL::bigint, NULL::date, NULL::int, first_played_at_utc
            FROM first_play
            WHERE first_played_at_utc IS NOT NULL
            UNION ALL
            SELECT {PlayKindRecent}::smallint, "Id", "SongId", "Title"::text, "Artist"::text, NULL::text, "Album"::text, NULL::text, NULL::int, NULL::bigint, NULL::date, NULL::int, "PlayedAtUtc"
            FROM recent
            UNION ALL
            SELECT {PlayKindRollup}::smallint, NULL::bigint, "SongId", NULL::text, "Artist"::text, "AlbumArtist"::text, "Album"::text, "Genre"::text, streams, seconds, NULL::date, NULL::int, latest_played_at_utc
            FROM play_rollups
            UNION ALL
            SELECT {PlayKindLocalHourBucket}::smallint, NULL::bigint, NULL::int, NULL::text, NULL::text, NULL::text, NULL::text, NULL::text, streams, seconds, local_date, local_hour, NULL::timestamptz
            FROM local_hour_buckets
            UNION ALL
            SELECT {PlayKindMostRepeated}::smallint, NULL::bigint, "SongId", NULL::text, NULL::text, NULL::text, NULL::text, NULL::text, streams, NULL::bigint, local_date, NULL::int, latest_played_at_utc
            FROM most_repeated
            UNION ALL
            SELECT {PlayKindMetadata}::smallint, NULL::bigint, "SongId", "Title"::text, "Artist"::text, NULL::text, "Album"::text, NULL::text, NULL::int, NULL::bigint, NULL::date, NULL::int, "PlayedAtUtc"
            FROM play_metadata
            """;
    }

    private static string BuildSkipsSql(bool scopedToUser, bool hasFrom)
    {
        var rangeWhere = (scopedToUser, hasFrom) switch
        {
            (true, true) => """WHERE "UserId" = @userId AND "SkippedAtUtc" >= @fromUtc""",
            (true, false) => """WHERE "UserId" = @userId""",
            (false, true) => """WHERE "SkippedAtUtc" >= @fromUtc""",
            (false, false) => "",
        };

        return $"""
            WITH
            in_range_skips AS MATERIALIZED (
                SELECT
                    "Id",
                    "SongId",
                    "SkippedAtUtc",
                    "PositionSeconds",
                    "Title"::text AS "Title",
                    "Artist"::text AS "Artist",
                    "Album"::text AS "Album"
                FROM "SongSkips"
                {rangeWhere}
            ),
            total_skips AS (
                SELECT COUNT(*)::int AS total
                FROM in_range_skips
            ),
            top_skipped_songs AS (
                SELECT
                    "SongId",
                    COUNT(*)::int AS skips,
                    MAX("SkippedAtUtc") AS latest_skipped_at_utc
                FROM in_range_skips
                GROUP BY "SongId"
                ORDER BY COUNT(*) DESC, MAX("SkippedAtUtc") DESC, "SongId" ASC
                LIMIT {SkipStatsCalculator.TopTracksLimit}
            ),
            top_skip_positions AS (
                SELECT
                    s."SongId",
                    s."PositionSeconds"
                FROM in_range_skips s
                INNER JOIN top_skipped_songs t ON s."SongId" = t."SongId"
                WHERE s."PositionSeconds" IS NOT NULL
            ),
            skip_metadata AS (
                SELECT DISTINCT ON (s."SongId", s."SkippedAtUtc")
                    s."SongId",
                    s."SkippedAtUtc",
                    s."Title",
                    s."Artist",
                    s."Album"
                FROM in_range_skips s
                INNER JOIN top_skipped_songs t
                    ON s."SongId" = t."SongId" AND s."SkippedAtUtc" = t.latest_skipped_at_utc
                ORDER BY s."SongId", s."SkippedAtUtc", s."Id" DESC
            ),
            skip_artist_rollups AS (
                SELECT
                    "Artist",
                    COUNT(*)::int AS skips,
                    MAX("SkippedAtUtc") AS latest_skipped_at_utc
                FROM in_range_skips
                WHERE "Artist" IS NOT NULL
                GROUP BY "Artist"
            )
            SELECT {SkipKindTotal}::smallint, NULL::int, total, NULL::double precision, NULL::text, NULL::text, NULL::text, NULL::timestamptz
            FROM total_skips
            WHERE total > 0
            UNION ALL
            SELECT {SkipKindTopSong}::smallint, "SongId", skips, NULL::double precision, NULL::text, NULL::text, NULL::text, latest_skipped_at_utc
            FROM top_skipped_songs
            UNION ALL
            SELECT {SkipKindPosition}::smallint, "SongId", NULL::int, "PositionSeconds", NULL::text, NULL::text, NULL::text, NULL::timestamptz
            FROM top_skip_positions
            UNION ALL
            SELECT {SkipKindMetadata}::smallint, "SongId", NULL::int, NULL::double precision, "Title"::text, "Artist"::text, "Album"::text, "SkippedAtUtc"
            FROM skip_metadata
            UNION ALL
            SELECT {SkipKindArtistRollup}::smallint, NULL::int, skips, NULL::double precision, NULL::text, "Artist"::text, NULL::text, latest_skipped_at_utc
            FROM skip_artist_rollups
            """;
    }
}
