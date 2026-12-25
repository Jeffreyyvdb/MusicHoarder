using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// What an account last read from the database, handed out again for as long as the database proves
/// that reading it again would give the same.
///
/// <para>
/// The proof is <c>pg_current_snapshot()</c>, which decides which rows a statement can see. It moves
/// whenever a transaction that wrote anything ends, in any table, so while it stands every row reads
/// the same. Nothing has to be invalidated by whoever writes, and no answer is ever a moment old.
/// </para>
/// <para>
/// <b>Only for reads made of database rows and nothing else.</b> The time of day, a file's presence
/// and a setting do not move the snapshot, so whatever depends on one stays outside
/// <c>read</c>. What it returns is shared between requests and must not be changed.
/// </para>
/// </summary>
public sealed class SnapshotCache
{
    /// <summary>
    /// Names one run of the database server as SQL text. When a single backend crashes, Postgres recovers
    /// from its log without changing <c>pg_postmaster_start_time()</c>, and commits that did not wait for
    /// the disk (<c>synchronous_commit = off</c>) can roll back — handing their transaction ids and row
    /// versions out again. Crash recovery resets the stats collector, advancing
    /// <c>pg_stat_get_bgwriter_stat_reset_time()</c>, which is <c>PUBLIC</c>-readable and O(1).
    /// </summary>
    internal const string ServerRunSql =
        "concat_ws('/', pg_postmaster_start_time(), pg_stat_get_bgwriter_stat_reset_time())";

    /// <summary>
    /// The snapshot as SQL text, with the database and the server run it belongs to: a restore to an
    /// earlier point hands the same transaction ids out again, and cannot happen without a restart.
    /// </summary>
    internal const string SnapshotSql =
        $"concat_ws('|', current_database(), {ServerRunSql}, pg_current_snapshot())";

    /// <summary>Answers held over all accounts. The callers keep them small: counts and short lists.</summary>
    private const int MaxHeld = 500;

    private readonly ConcurrentDictionary<(Guid Caller, string What), (string Snapshot, object Value)> _held = new();

    /// <param name="caller">Whose rows the ambient tenancy filter gives <paramref name="read"/>.</param>
    /// <param name="what">Names the read; it is the same for the same query only.</param>
    /// <param name="keep">Asked after <paramref name="read"/>; false when what it gave is not to be handed out again.</param>
    internal static Task<T> ReadAsync<T>(
        SnapshotCache? cache, MusicHoarderDbContext db, Guid caller, string what, Func<Task<T>> read,
        CancellationToken ct = default, Func<bool>? keep = null)
        where T : class =>
        // Inside a transaction the caller's own writes are visible without moving the snapshot.
        cache is null || caller == Guid.Empty || !db.Database.IsNpgsql() || db.Database.CurrentTransaction is not null
            ? read()
            : cache.GetAsync(db, (caller, what), read, keep, ct);

    private async Task<T> GetAsync<T>(
        MusicHoarderDbContext db, (Guid, string) key, Func<Task<T>> read, Func<bool>? keep, CancellationToken ct)
        where T : class
    {
        // One connection throughout: over several hosts, each statement could otherwise reach another
        // server, and the snapshot of one says nothing about what was read from the next.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            return await GetOnOneConnectionAsync(db, key, read, keep, ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<T> GetOnOneConnectionAsync<T>(
        MusicHoarderDbContext db, (Guid, string) key, Func<Task<T>> read, Func<bool>? keep, CancellationToken ct)
        where T : class
    {
        var before = await SnapshotAsync(db, ct);
        if (_held.TryGetValue(key, out var held) && held.Snapshot == before)
            return (T)held.Value;

        var value = await read();
        if (keep is not null && !keep())
            return value;
        // Several statements each see their own snapshot. Only when it stood throughout do they agree
        // with one another and with the snapshot the answer is kept under.
        if (await SnapshotAsync(db, ct) == before)
        {
            if (_held.Count >= MaxHeld)
                _held.Clear();
            _held[key] = (before, value);
        }
        return value;
    }

    private static Task<string> SnapshotAsync(MusicHoarderDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>($"SELECT {SnapshotSql} AS \"Value\"").SingleAsync(ct);
}
