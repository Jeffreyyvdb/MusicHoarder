using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Takes the MusicBrainz tags that are no genre (<see cref="KnownGenres"/>) out of the songs, plays and
/// skips saved before the mapping checked them. A label is removed only when MusicBrainz is on record as its
/// source, in a stored answer or in the enrichment's change log, so a genre the user typed stays. Changes
/// nothing once the rows are clean.
/// </summary>
public static class StoredGenreCleanup
{
    private const int BatchSize = 100;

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
            var fromMusicBrainz = await MusicBrainzLabelsAsync(db, batch, ct);
            changed += await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                // An edit saved between the read and the write would be overwritten.
                await db.Database.ExecuteSqlAsync(
                    $"SELECT 1 FROM \"Songs\" WHERE \"Id\" = ANY({batch}) ORDER BY \"Id\" FOR UPDATE", ct);

                var cleanedSongs = 0;
                foreach (var song in await db.Songs.IgnoreQueryFilters().Where(s => batch.Contains(s.Id)).ToListAsync(ct))
                {
                    // The builder is writing the file from the genre it already read, and will mark the song
                    // Done over a re-tag queued now. The next pass takes it.
                    if (song.LibraryBuildStatus is LibraryBuildStatus.Copied or LibraryBuildStatus.Tagged)
                        continue;
                    var cleaned = Clean(song.Genre, fromMusicBrainz[song.Id].Contains, removed);
                    if (cleaned == song.Genre)
                        continue;

                    song.Genre = cleaned;
                    cleanedSongs++;
                    // In place: the interceptor's full reset would take the song out of the library until it is
                    // rebuilt. It leaves a song alone that is no longer Done.
                    if (retagBuiltFiles && song.LibraryBuildStatus == LibraryBuildStatus.Done && LibraryOwner.Owns(song.OwnerUserId))
                        song.RequeueForRetag();
                }

                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return cleanedSongs;
            });
            db.ChangeTracker.Clear();
        }

        return changed;
    }

    /// <summary>
    /// The labels that are no genre and that MusicBrainz gave, by song; of every song when
    /// <paramref name="songIds"/> is null. Only MusicBrainz supplies genres, so every genre in the change log is its.
    /// </summary>
    private static async Task<ILookup<int, string>> MusicBrainzLabelsAsync(
        MusicHoarderDbContext db, int[]? songIds, CancellationToken ct)
    {
        var labels = new HashSet<(int SongId, string Label)>();
        void Add(int songId, string? genre) =>
            labels.UnionWith(MultiValue.Split(genre).Where(l => !KnownGenres.Contains(l)).Select(l => (songId, l)));

        var answers = db.SongProviderAttempts.IgnoreQueryFilters()
            .Where(a => a.Provider == EnrichmentProvider.MusicBrainzWeb && a.MatchedDataJson != null);
        var changes = db.SongMetadataChanges.IgnoreQueryFilters()
            .Where(c => c.FieldName == "Genre" && c.NewValue != null);
        if (songIds is not null)
        {
            answers = answers.Where(a => songIds.Contains(a.SongId));
            changes = changes.Where(c => songIds.Contains(c.SongId));
        }

        await foreach (var a in answers.Select(a => new { a.SongId, a.MatchedDataJson }).AsAsyncEnumerable().WithCancellation(ct))
            Add(a.SongId, GenreIn(a.MatchedDataJson!));
        await foreach (var c in changes.Select(c => new { c.SongId, c.NewValue }).AsAsyncEnumerable().WithCancellation(ct))
            Add(c.SongId, c.NewValue);

        return labels.ToLookup(l => l.SongId, l => l.Label);
    }

    /// <summary>
    /// The updates for one table of genre copies. A copy outlives its song and the answer the song had, so
    /// a label MusicBrainz gave to any song counts, unless the copy's own song still has it.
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

        var fromMusicBrainz = (await MusicBrainzLabelsAsync(db, songIds: null, ct)).SelectMany(l => l).ToHashSet();

        return suspect
            .Select(s =>
            {
                var onSong = MultiValue.Split(current.GetValueOrDefault(s.SongId));
                return (s.SongId, s.Genre,
                    Cleaned: Clean(s.Genre, label => fromMusicBrainz.Contains(label) && !onSong.Contains(label), removed));
            })
            .Where(s => s.Cleaned != s.Genre)
            .GroupBy(s => (s.Genre, s.Cleaned))
            .Select(g => new SnapshotUpdate(g.Key.Genre, g.Select(s => s.SongId).ToList(), g.Key.Cleaned))
            .ToList();
    }

    private static bool HasUnknownLabel(string genre) => MultiValue.Split(genre).Any(label => !KnownGenres.Contains(label));

    private static string? Clean(string? genre, Func<string, bool> remove, SortedSet<string> removed)
    {
        var labels = MultiValue.Split(genre);
        var kept = labels.Where(label => KnownGenres.Contains(label) || !remove(label)).ToArray();
        if (kept.Length == labels.Length)
            return genre;

        removed.UnionWith(labels.Except(kept));
        return MultiValue.Join(kept);
    }

    private static string? GenreIn(string matchedDataJson)
    {
        try
        {
            return JsonSerializer.Deserialize<EnrichmentProviderResult>(matchedDataJson)?.Genre;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Snapshot(int SongId, string Genre);

    private sealed record SnapshotUpdate(string Genre, List<int> SongIds, string? Cleaned);
}
