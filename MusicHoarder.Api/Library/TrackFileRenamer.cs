using System.IO.Abstractions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Gives built files named in the other <see cref="TrackFileNameFormat"/> their new name. The file is moved
/// inside its folder, never rebuilt, so what is in it stays as it is, and never onto a name that another
/// song or any file on disk has: such a file keeps its old name until the new one is free. Runs only
/// inside a library build run, so no build writes these files meanwhile.
/// </summary>
public sealed partial class TrackFileRenamer(
    MusicHoarderDbContext db,
    IDestinationPathResolver resolver,
    IFileSystem fileSystem,
    IOptions<MusicEnricherOptions> options,
    ILogger<TrackFileRenamer> logger)
{
    /// <summary>What <see cref="IDestinationPathResolver.ResolveFileName"/> and the comparison read.</summary>
    private static readonly SongColumnSet Columns = new(
        nameof(SongMetadata.Id),
        nameof(SongMetadata.SourcePath),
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

    private sealed record Rename(int SongId, string From, string To);

    /// <summary>The path a track gets when both its plain and its numbered name are taken: <c>01 - Title (2).flac</c>.</summary>
    internal static string WithCounter(string path, int counter) =>
        Path.Combine(
            Path.GetDirectoryName(path) ?? string.Empty,
            $"{Path.GetFileNameWithoutExtension(path)} ({counter}){Path.GetExtension(path)}");

    [GeneratedRegex(@" \(\d+\)(?=(\.[^.]*)?$)")]
    private static partial Regex Counter { get; }

    public async Task<bool> HasWorkAsync(TrackFileNameFormat wanted, CancellationToken ct)
        => (await FindAsync(wanted, ct)).Count > 0;

    /// <returns>How many files were renamed.</returns>
    public async Task<int> RenameAsync(TrackFileNameFormat wanted, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var renamed = 0;
            foreach (var rename in await FindAsync(wanted, ct))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await TryRenameAsync(rename, ct))
                        renamed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbUpdateException)
                {
                    logger.LogWarning(ex, "Could not rename {From} to {To} for song {SongId}; it keeps its name for now",
                        rename.From, rename.To, rename.SongId);
                }
                db.ChangeTracker.Clear();
            }

            total += renamed;
            // Every rename can free the name another track is waiting for.
            if (renamed == 0)
                return total;
        }
    }

    private async Task<List<Rename>> FindAsync(TrackFileNameFormat wanted, CancellationToken ct)
    {
        if (options.Value.StorageMode == StorageMode.Hosted)
            return [];

        var other = wanted == TrackFileNameFormat.Numbered ? TrackFileNameFormat.TitleOnly : TrackFileNameFormat.Numbered;

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && (s.DestinationPath != null || s.PreviousDestinationPath != null))
            .OrderBy(s => s.DiscNumber ?? 1).ThenBy(s => s.TrackNumber).ThenBy(s => s.Id)
            .WithOnly(db, Columns)
            .ToListAsync(ct);

        // Compared without case, because the library often sits on a share that ignores it.
        var taken = songs
            .SelectMany(s => new[] { s.DestinationPath, s.PreviousDestinationPath })
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var renames = new List<Rename>();
        foreach (var song in songs)
        {
            // Anything else is about to be built, which names it.
            if (song.LibraryBuildStatus != LibraryBuildStatus.Done
                || song.DestinationPath is not { } from
                || song.PreviousDestinationPath is not null
                || song.SourcePath == from)
            {
                continue;
            }

            var current = Path.GetFileName(from);
            var target = resolver.ResolveFileName(song, wanted);
            var otherName = resolver.ResolveFileName(song, other);
            var withoutCounter = Counter.Replace(current, string.Empty);
            if (current == target || (current != otherName && withoutCounter != otherName && withoutCounter != target))
                continue;

            var to = Path.Combine(Path.GetDirectoryName(from)!, target);
            if (taken.Add(to))
                renames.Add(new Rename(song.Id, from, to));
        }

        return renames;
    }

    private async Task<bool> TryRenameAsync(Rename rename, CancellationToken ct)
    {
        var (songId, from, to) = rename;
        var fromExists = fileSystem.File.Exists(from);
        // Without the old file, the one under the new name is this song's: a rename that stopped before it
        // was saved. With it, the new name belongs to a file MusicHoarder does not know, which must stay.
        if (fromExists == fileSystem.File.Exists(to))
        {
            if (fromExists)
                logger.LogWarning("Keeping {From}: {To} is already a file in the library folder", from, to);
            return false;
        }

        // Nobody links a song to the file while it moves.
        using var claim = await AudioAssetRegistry.ClaimAsync(ct);
        if (AudioAssetRegistry.IsRestampReserved(from))
            return false;

        // Read again: the song may have been reset or rebuilt since the search.
        var song = await db.Songs.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == songId, ct);
        if (song is null || song.IsDeleted || song.IsDuplicate || song.LibraryBuildStatus != LibraryBuildStatus.Done
            || song.DestinationPath != from || song.PreviousDestinationPath is not null)
        {
            return false;
        }

        // Another row that plays this very file would lose it.
        var stored = AudioAssetRegistry.NormalizePath(from);
        if (await db.Songs.IgnoreQueryFilters().AnyAsync(s => s.Id != songId && s.DeletedAtUtc == null
                && (s.DestinationPath == from || s.PreviousDestinationPath == from || s.SourcePath == from || s.SourcePath == stored), ct))
        {
            return false;
        }

        // An instance that ran in hosted storage registered library copies as stored files.
        foreach (var asset in await db.AudioAssets.Where(a => a.PurgedAtUtc == null && a.StoragePath == stored).ToListAsync(ct))
            asset.StoragePath = AudioAssetRegistry.NormalizePath(to);
        song.MarkLibraryFileMoved(to);

        // From here on not cancellable: the file and the row change together.
        if (fromExists)
            fileSystem.File.Move(from, to);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch when (fromExists)
        {
            fileSystem.File.Move(to, from);
            throw;
        }

        return true;
    }
}
