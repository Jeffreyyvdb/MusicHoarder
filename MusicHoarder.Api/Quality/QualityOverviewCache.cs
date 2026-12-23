using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Quality;

/// <summary>
/// Each account's last <c>GET /api/quality/overview</c> answer, given again only while nothing it was
/// computed from has changed. The Pipeline page asks for it every 30 seconds, and computing it reads
/// every grade.
/// <para>
/// The stamp covers the caller's <c>SongQualityGrades</c> and <c>Songs</c> rows by version (see
/// <see cref="RowVersions"/>), so a dismissed flag or a new grade shows on the next request. The
/// overview must not read a column on the ignore list of <see cref="RowVersions.List"/>, nor another
/// table, without the stamp covering it too.
/// </para>
/// <para>
/// Reading the stamp costs about a third of the overview itself, so a request that is not part of a
/// polling run (none from the account within <see cref="PollingWindow"/>) skips it and just reads.
/// </para>
/// </summary>
public sealed class QualityOverviewCache(TimeProvider clock)
{
    internal static readonly TimeSpan PollingWindow = TimeSpan.FromMinutes(2);

    private sealed record Entry(DateTimeOffset AskedAt, string? Stamp, object? Overview);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    public async Task<object> GetAsync(
        MusicHoarderDbContext db, Guid userId, string currentModel, Func<Task<object>> read, CancellationToken ct)
    {
        // Without a caller nothing scopes the rows; without Postgres there are no row versions.
        if (userId == Guid.Empty || !db.Database.IsNpgsql())
            return await read();

        var now = clock.GetUtcNow();
        if (!_entries.TryGetValue(userId, out var held) || now - held.AskedAt > PollingWindow)
        {
            _entries[userId] = new Entry(now, null, null);
            return await read();
        }

        // Read before the overview, so a write in between leaves a stamp that is too old, never too new.
        var stamp = currentModel + "|" + await ReadRowVersionsAsync(db, userId, ct);
        if (held.Overview is { } overview && held.Stamp == stamp)
        {
            _entries[userId] = held with { AskedAt = now };
            return overview;
        }

        overview = await read();
        _entries[userId] = new Entry(now, stamp, overview);
        return overview;
    }

    /// <summary>Row versions compare only within one run of one database server, so its start time is part of it.</summary>
    private static readonly string Sql = $"""
        SELECT concat_ws('|',
          pg_postmaster_start_time()::text,
          (SELECT {RowVersions.FoldSql("g", "\"Id\"", RowVersions.Physical("g"))}
             FROM "SongQualityGrades" g WHERE g."OwnerUserId" = @caller),
          (SELECT {RowVersions.FoldSql("s", "\"Id\"", RowVersions.Kept("s", RowVersions.List))}
             FROM "Songs" s WHERE s."OwnerUserId" = @caller)
        ) AS "Value"
        """;

    private static Task<string> ReadRowVersionsAsync(MusicHoarderDbContext db, Guid userId, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>(Sql, new Npgsql.NpgsqlParameter<Guid>("caller", userId)).SingleAsync(ct);
}
