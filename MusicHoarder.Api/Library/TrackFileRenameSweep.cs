using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Queues built files named in the other <see cref="TrackFileNameFormat"/> for a rebuild, so changing
/// the setting also renames the files that were built before the change.
/// </summary>
public sealed partial class TrackFileRenameSweep(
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

    /// <summary>The path a track gets when both its plain and its numbered name are taken: <c>01 - Title (2).flac</c>.</summary>
    internal static string WithCounter(string path, int counter) =>
        Path.Combine(
            Path.GetDirectoryName(path) ?? string.Empty,
            $"{Path.GetFileNameWithoutExtension(path)} ({counter}){Path.GetExtension(path)}");

    [GeneratedRegex(@" \(\d+\)(?=(\.[^.]*)?$)")]
    private static partial Regex Counter { get; }

    /// <param name="alreadyQueued">Songs not to queue again. The ones queued now are added.</param>
    /// <returns>How many songs were queued.</returns>
    public async Task<int> QueueAsync(TrackFileNameFormat wanted, HashSet<int> alreadyQueued, CancellationToken ct)
    {
        if (options.Value.StorageMode == StorageMode.Hosted)
            return 0;

        var other = wanted == TrackFileNameFormat.Numbered ? TrackFileNameFormat.TitleOnly : TrackFileNameFormat.Numbered;

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && (s.DestinationPath != null || s.PreviousDestinationPath != null))
            .WithOnly(db, Columns)
            .ToListAsync(ct);

        // A name another track has must be given up first. In TitleOnly it may never be: that track keeps it.
        var taken = songs
            .SelectMany(s => new[] { s.DestinationPath, s.PreviousDestinationPath })
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ids = songs
            .Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done
                && s.DestinationPath is not null
                && s.PreviousDestinationPath is null
                && !alreadyQueued.Contains(s.Id))
            .Where(s =>
            {
                var current = Path.GetFileName(s.DestinationPath!);
                var target = resolver.ResolveFileName(s, wanted);
                var otherName = resolver.ResolveFileName(s, other);
                var withoutCounter = Counter.Replace(current, string.Empty);
                return current != target
                    && (current == otherName || withoutCounter == otherName || withoutCounter == target)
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
            alreadyQueued.UnionWith(chunk);
        }

        return ids.Count;
    }
}
