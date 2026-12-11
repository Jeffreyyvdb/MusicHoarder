using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>One library file that more than one live, non-duplicate song row claims.</summary>
public sealed record SharedDestinationPath(string DestinationPath, IReadOnlyList<int> SongIds);

/// <summary>
/// Finds library files claimed by more than one live, non-duplicate song row. Rows built before the
/// builder's path guards can share one <see cref="SongMetadata.DestinationPath"/>; the guards now
/// fail a rebuild of either row instead of overwriting the other's audio, so these rows sit in the
/// library until someone retires one of them. This report is how they surface: the builder logs it
/// once at startup. It only reads.
/// </summary>
public static class SharedDestinationPathReport
{
    public static async Task<IReadOnlyList<SharedDestinationPath>> FindAsync(
        MusicHoarderDbContext db, int limit, CancellationToken ct = default)
    {
        var sharedPaths = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic
                && s.DestinationPath != null && s.DestinationPath != "")
            .GroupBy(s => s.DestinationPath!)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .OrderBy(p => p)
            .Take(limit)
            .ToListAsync(ct);
        if (sharedPaths.Count == 0)
            return [];

        var holders = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate && !s.IsSynthetic
                && sharedPaths.Contains(s.DestinationPath!))
            .Select(s => new { s.Id, Path = s.DestinationPath! })
            .ToListAsync(ct);

        return holders
            .GroupBy(h => h.Path, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new SharedDestinationPath(g.Key, g.Select(h => h.Id).Order().ToList()))
            .ToList();
    }
}
