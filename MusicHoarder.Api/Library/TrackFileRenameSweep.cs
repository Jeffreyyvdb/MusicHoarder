using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Queues built files named in the other <see cref="TrackFileNameFormat"/> for a rebuild, so changing
/// the setting also renames the files that were built before the change. Runs once per process, since
/// the setting is only read at startup.
/// </summary>
public sealed class TrackFileRenameSweep(
    MusicHoarderDbContext db, IDestinationPathResolver resolver, IOptions<MusicEnricherOptions> options)
{
    private const int SaveBatchSize = 500;

    /// <summary>What <see cref="IDestinationPathResolver.ResolveFileName"/> and the comparison read.</summary>
    private static readonly SongColumnSet Columns = new(
        nameof(SongMetadata.Id),
        nameof(SongMetadata.DestinationPath),
        nameof(SongMetadata.LibraryBuildStatus),
        nameof(SongMetadata.PreviousDestinationPath),
        nameof(SongMetadata.Title),
        nameof(SongMetadata.FileName),
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.IsUnreleased),
        nameof(SongMetadata.TrackNumber),
        nameof(SongMetadata.DiscNumber),
        nameof(SongMetadata.TotalDiscs));

    /// <returns>How many songs were queued.</returns>
    public async Task<int> QueueAsync(CancellationToken ct)
    {
        if (options.Value.StorageMode == StorageMode.Hosted)
            return 0;

        var wanted = options.Value.TrackFileNameFormat;
        var other = wanted == TrackFileNameFormat.Numbered ? TrackFileNameFormat.TitleOnly : TrackFileNameFormat.Numbered;

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && (s.DestinationPath != null || s.PreviousDestinationPath != null))
            .WithOnly(db, Columns)
            .ToListAsync(ct);

        // A track that keeps its number because another track has the plain name must not be queued on every start.
        var taken = songs
            .SelectMany(s => new[] { s.DestinationPath, s.PreviousDestinationPath })
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ids = songs
            .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done
                && s.DestinationPath is not null
                && s.PreviousDestinationPath is null)
            .Where(s =>
            {
                var current = Path.GetFileName(s.DestinationPath!);
                var target = resolver.ResolveFileName(s, wanted);
                return current != target
                    && current == resolver.ResolveFileName(s, other)
                    && !taken.Contains(Path.Combine(Path.GetDirectoryName(s.DestinationPath!)!, target));
            })
            .Select(s => s.Id)
            .ToList();

        foreach (var chunk in ids.Chunk(SaveBatchSize))
        {
            var rows = await db.Songs.IgnoreQueryFilters().Where(s => chunk.Contains(s.Id)).ToListAsync(ct);
            foreach (var row in rows)
                row.QueueRename();
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        return ids.Count;
    }
}
