using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Takes the MusicBrainz tags that are no genre (<see cref="KnownGenres"/>) out of the songs, plays and
/// skips saved before the mapping checked them. A genre the user typed stays: an edit locks the song, and
/// on a locked song only the labels in its own MusicBrainz answer are removed. Runs at startup and changes
/// nothing once the rows are clean.
/// </summary>
public static class StoredGenreCleanup
{
    private const int BatchSize = 500;

    public sealed record Result(int Songs, int Plays, int Skips, IReadOnlyCollection<string> RemovedLabels);

    /// <param name="retagBuiltFiles">Whether built files are re-tagged in place, see
    /// <see cref="LyricsProbeShiftRepair.RetagsBuiltFiles"/>.</param>
    public static async Task<Result> RunAsync(MusicHoarderDbContext db, bool retagBuiltFiles, CancellationToken ct = default)
    {
        var removed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        var songs = await CleanSongsAsync(db, retagBuiltFiles, removed, ct);

        var plays = 0;
        foreach (var (genre, songIds, cleaned) in await PlanSnapshotsAsync(
            db, db.ListeningEvents.IgnoreQueryFilters().Where(e => e.Genre != null).Select(e => new Snapshot(e.SongId, e.Genre!)), removed, ct))
        {
            plays += await db.ListeningEvents.IgnoreQueryFilters()
                .Where(e => e.Genre == genre && songIds.Contains(e.SongId))
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.Genre, cleaned), ct);
        }

        var skips = 0;
        foreach (var (genre, songIds, cleaned) in await PlanSnapshotsAsync(
            db, db.SongSkips.IgnoreQueryFilters().Where(e => e.Genre != null).Select(e => new Snapshot(e.SongId, e.Genre!)), removed, ct))
        {
            skips += await db.SongSkips.IgnoreQueryFilters()
                .Where(e => e.Genre == genre && songIds.Contains(e.SongId))
                .ExecuteUpdateAsync(set => set.SetProperty(e => e.Genre, cleaned), ct);
        }

        return new Result(songs, plays, skips, removed);
    }

    private static async Task<int> CleanSongsAsync(
        MusicHoarderDbContext db, bool retagBuiltFiles, SortedSet<string> removed, CancellationToken ct)
    {
        var genres = await db.Songs.IgnoreQueryFilters()
            .Where(s => s.Genre != null)
            .Select(s => s.Genre!)
            .Distinct()
            .ToListAsync(ct);
        var suspect = genres.Where(HasUnknownLabel).ToList();
        if (suspect.Count == 0)
            return 0;

        var ids = await db.Songs.IgnoreQueryFilters()
            .Where(s => suspect.Contains(s.Genre!))
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var changed = 0;
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var answers = (await db.SongProviderAttempts.IgnoreQueryFilters()
                    .Where(a => batch.Contains(a.SongId)
                        && a.Song.IsManuallyApproved
                        && a.Provider == EnrichmentProvider.MusicBrainzWeb
                        && a.MatchedDataJson != null)
                    .Select(a => new { a.SongId, a.MatchedDataJson })
                    .ToListAsync(ct))
                .ToLookup(a => a.SongId, a => a.MatchedDataJson!);

            foreach (var song in await db.Songs.IgnoreQueryFilters().Where(s => batch.Contains(s.Id)).ToListAsync(ct))
            {
                var fromMusicBrainz = song.IsManuallyApproved
                    ? answers[song.Id].SelectMany(GenresIn).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : null;
                var cleaned = Clean(song.Genre, keep: label => fromMusicBrainz?.Contains(label) == false, removed);
                if (cleaned == song.Genre)
                    continue;

                song.Genre = cleaned;
                changed++;
                // In place: the interceptor's full reset would take the song out of the library until it is
                // rebuilt. It leaves a song alone that is no longer Done.
                if (retagBuiltFiles && song.LibraryBuildStatus == LibraryBuildStatus.Done && LibraryOwner.Owns(song.OwnerUserId))
                    song.RequeueForRetag();
            }

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        return changed;
    }

    /// <summary>
    /// The updates for one table of genre copies. A copy keeps an unknown label only while its song still
    /// has it, which after <see cref="CleanSongsAsync"/> means the user typed it.
    /// </summary>
    private static async Task<List<SnapshotUpdate>> PlanSnapshotsAsync(
        MusicHoarderDbContext db, IQueryable<Snapshot> snapshots, SortedSet<string> removed, CancellationToken ct)
    {
        var suspect = (await snapshots.Distinct().ToListAsync(ct))
            .Where(s => HasUnknownLabel(s.Genre))
            .ToList();
        if (suspect.Count == 0)
            return [];

        var songIds = suspect.Select(s => s.SongId).Distinct().ToList();
        var current = await db.Songs.IgnoreQueryFilters()
            .Where(s => songIds.Contains(s.Id) && s.Genre != null)
            .ToDictionaryAsync(s => s.Id, s => s.Genre, ct);

        return suspect
            .Select(s =>
            {
                var typed = MultiValue.Split(current.GetValueOrDefault(s.SongId));
                return (s.SongId, s.Genre,
                    Cleaned: Clean(s.Genre, label => typed.Contains(label, StringComparer.OrdinalIgnoreCase), removed));
            })
            .Where(s => s.Cleaned != s.Genre)
            .GroupBy(s => (s.Genre, s.Cleaned))
            .Select(g => new SnapshotUpdate(g.Key.Genre, g.Select(s => s.SongId).ToList(), g.Key.Cleaned))
            .ToList();
    }

    private static bool HasUnknownLabel(string genre) => MultiValue.Split(genre).Any(label => !KnownGenres.Contains(label));

    private static string? Clean(string? genre, Func<string, bool> keep, SortedSet<string> removed)
    {
        var labels = MultiValue.Split(genre);
        var kept = labels.Where(label => KnownGenres.Contains(label) || keep(label)).ToArray();
        if (kept.Length == labels.Length)
            return genre;

        removed.UnionWith(labels.Except(kept));
        return MultiValue.Join(kept);
    }

    private static string[] GenresIn(string matchedDataJson)
    {
        try
        {
            return MultiValue.Split(JsonSerializer.Deserialize<EnrichmentProviderResult>(matchedDataJson)?.Genre);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed record Snapshot(int SongId, string Genre);

    private sealed record SnapshotUpdate(string Genre, List<int> SongIds, string? Cleaned);
}
