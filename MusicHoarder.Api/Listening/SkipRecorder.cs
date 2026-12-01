using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Listening;

/// <summary>One skip as a client reports it. <see cref="Source"/> is free text so a newer client's value never fails the batch.</summary>
public sealed record SkipReport(Guid Id, int SongId, DateTime SkippedAtUtc, double? PositionSeconds, string? Source);

public sealed record SkipBatch(IReadOnlyList<SkipReport>? Skips);

public sealed record SkipsRecorded(int Recorded);

/// <summary>
/// Stores a client's reported skips for the caller. Idempotent by (user, client id): a retry, or two
/// concurrent copies of one batch, records each skip once.
/// </summary>
public static class SkipRecorder
{
    public const int MaxBatch = 200;
    public static readonly TimeSpan MaxFuture = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(90);

    private sealed record SongRow(
        int Id, string? Title, string FileName, string? Artist, string? AlbumArtist, string? Album, string? Genre,
        int? DurationSeconds);

    public static async Task<int> RecordAsync(
        MusicHoarderDbContext db, ILibraryScope scope, Guid userId, IReadOnlyList<SkipReport> reports,
        DateTime nowUtc, CancellationToken ct)
    {
        var reported = reports
            .Where(r => r.Id != Guid.Empty)
            .DistinctBy(r => r.Id)
            .Select(r => (Report: r, At: Normalize(r.SkippedAtUtc, nowUtc)))
            .Where(x => x.At >= nowUtc - MaxAge)
            .ToList();
        if (reported.Count == 0)
            return 0;

        var songs = await ResolveSongsAsync(db, scope, reported.Select(x => x.Report.SongId).Distinct().ToList(), ct);
        var pending = reported.Where(x => songs.ContainsKey(x.Report.SongId)).ToList();
        if (pending.Count == 0)
            return 0;

        SongSkip ToRow((SkipReport Report, DateTime At) x)
        {
            var song = songs[x.Report.SongId];
            var tags = SongTags.Of(
                song.Title, song.FileName, song.Artist, song.AlbumArtist, song.Album, song.Genre, song.DurationSeconds);
            return SongSkip.From(
                userId, x.Report.Id, song.Id, tags, x.At,
                Position(x.Report.PositionSeconds, song.DurationSeconds), ParseSource(x.Report.Source));
        }

        // A concurrent copy of this batch may store the same ids between the read and the save. The
        // unique (UserId, ClientId) index refuses the second writer, which then reads again and
        // stores what is left. Rows are rebuilt each attempt: a failed save leaves its entities
        // carrying generated keys.
        for (var attempt = 0; ; attempt++)
        {
            var ids = pending.Select(x => x.Report.Id).ToList();
            var known = await db.SongSkips.AsNoTracking()
                .Where(s => s.UserId == userId && ids.Contains(s.ClientId))
                .Select(s => s.ClientId)
                .ToListAsync(ct);
            var fresh = pending.Where(x => !known.Contains(x.Report.Id)).Select(ToRow).ToList();
            if (fresh.Count == 0)
                return 0;

            db.SongSkips.AddRange(fresh);
            try
            {
                await db.SaveChangesAsync(ct);
                return fresh.Count;
            }
            catch (DbUpdateException ex) when (attempt == 0
                && ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private static DateTime Normalize(DateTime at, DateTime nowUtc)
    {
        var utc = at.Kind switch
        {
            DateTimeKind.Utc => at,
            DateTimeKind.Local => at.ToUniversalTime(),
            _ => DateTime.SpecifyKind(at, DateTimeKind.Utc),
        };
        return utc > nowUtc + MaxFuture ? nowUtc : utc;
    }

    private static double? Position(double? seconds, int? duration)
    {
        if (seconds is not { } s || !double.IsFinite(s) || s < 0)
            return null;
        return duration is { } d ? Math.Min(s, d) : s;
    }

    private static SkipSource ParseSource(string? value) => value?.ToLowerInvariant() switch
    {
        "system" => SkipSource.System,
        "widget" => SkipSource.Widget,
        "assistant" => SkipSource.Assistant,
        _ => SkipSource.App,
    };

    /// <summary>
    /// The songs the caller may read: their own live rows, then each grantor's slice, one query per
    /// slice. Nothing maps a duplicate to its keeper, because a skip is about the song that was heard.
    /// </summary>
    private static async Task<Dictionary<int, SongRow>> ResolveSongsAsync(
        MusicHoarderDbContext db, ILibraryScope scope, List<int> ids, CancellationToken ct)
    {
        var found = new Dictionary<int, SongRow>();
        foreach (var slice in scope.Slices)
        {
            var remaining = ids.Where(id => !found.ContainsKey(id)).ToList();
            if (remaining.Count == 0)
                break;
            var rows = await scope.SongsFor(db, slice).AsNoTracking()
                .Where(s => remaining.Contains(s.Id) && s.DeletedAtUtc == null)
                .Select(s => new SongRow(
                    s.Id, s.Title, s.FileName, s.Artist, s.AlbumArtist, s.Album, s.Genre, s.DurationSeconds))
                .ToListAsync(ct);
            foreach (var row in rows)
                found[row.Id] = row;
        }
        return found;
    }
}
