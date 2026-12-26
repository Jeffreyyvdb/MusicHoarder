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
/// song or any file on disk has: such a file keeps its old name until the new one is free. Every move is
/// saved on the song before it happens, and <see cref="RecoverAsync"/> finishes one that was cut off. Runs
/// only inside a library build run, so no build writes these files meanwhile.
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

    /// <summary>
    /// Points songs at their file again when it moved but the song still has the old path: the process
    /// stopped before the move was saved, or a request that read the song earlier wrote the old path back.
    /// Must run before anything is built, or a build could take the name such a file has.
    /// </summary>
    public async Task RecoverAsync(CancellationToken ct)
    {
        var ids = await db.Songs.IgnoreQueryFilters()
            .Where(s => s.RenamedToPath != null
                && (s.DestinationPath == s.RenamedFromPath || s.PreviousDestinationPath == s.RenamedFromPath))
            .Select(s => s.Id)
            .ToListAsync(ct);
        foreach (var id in ids)
        {
            using var claim = await AudioAssetRegistry.ClaimAsync(ct);
            var song = await db.Songs.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (song is not { RenamedFromPath: { } from, RenamedToPath: { } to }
                || (song.DestinationPath != from && song.PreviousDestinationPath != from))
            {
                continue;
            }

            if (fileSystem.File.Exists(from)
                && !await db.Songs.IgnoreQueryFilters().AnyAsync(s => s.Id != id && s.DeletedAtUtc == null && s.DestinationPath == from, ct))
            {
                // The file never moved.
                song.ForgetLibraryFileMove();
            }
            else if (fileSystem.File.Exists(to)
                && !await db.Songs.IgnoreQueryFilters().AnyAsync(s => s.Id != id && s.DeletedAtUtc == null
                    && (s.DestinationPath == to || s.PreviousDestinationPath == to), ct))
            {
                logger.LogInformation("Song {SongId} follows its library file from {From} to {To}", id, from, to);
                await MoveStoredFileRecordAsync(from, to, ct);
                song.MarkLibraryFileMoved();
            }

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    // An instance that ran in hosted storage registered library copies as stored files.
    private async Task MoveStoredFileRecordAsync(string from, string to, CancellationToken ct)
    {
        var stored = AudioAssetRegistry.NormalizePath(from);
        foreach (var asset in await db.AudioAssets.Where(a => a.PurgedAtUtc == null && a.StoragePath == stored).ToListAsync(ct))
            asset.StoragePath = AudioAssetRegistry.NormalizePath(to);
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
            if (current == target || !(IsName(current, otherName) || IsName(withoutCounter, otherName) || IsName(withoutCounter, target)))
                continue;

            var to = Path.Combine(Path.GetDirectoryName(from)!, target);
            if (taken.Add(to))
                renames.Add(new Rename(song.Id, from, to));
        }

        if (renames.Count == 0)
            return renames;

        // A song in another library can play one of these files as its source, and may spell the path in
        // another case on a share that ignores it.
        var root = options.Value.DestinationDirectory;
        var lowerRoot = root.ToLowerInvariant();
        var playedElsewhere = (await db.Songs.IgnoreQueryFilters()
                .Where(s => s.DeletedAtUtc == null && (s.SourcePath.StartsWith(root) || s.SourcePath.ToLower().StartsWith(lowerRoot)))
                .Select(s => new { s.Id, s.SourcePath })
                .ToListAsync(ct))
            .ToLookup(s => s.SourcePath, s => s.Id, StringComparer.OrdinalIgnoreCase);
        return renames.Where(r => playedElsewhere[r.From].All(id => id == r.SongId)).ToList();

        // A copy of a track whose title differs only in case was built under the first copy's spelling.
        static bool IsName(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> TryRenameAsync(Rename rename, CancellationToken ct)
    {
        var (songId, from, to) = rename;
        if (!fileSystem.File.Exists(from))
            return false;
        if (fileSystem.File.Exists(to))
        {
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

        song.PlanLibraryFileMove(to);
        await db.SaveChangesAsync(ct);

        await MoveStoredFileRecordAsync(from, to, ct);
        song.MarkLibraryFileMoved();

        // From here on not cancellable: the file and the row change together.
        fileSystem.File.Move(from, to);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            fileSystem.File.Move(to, from);
            throw;
        }

        return true;
    }
}
