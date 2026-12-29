using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <param name="Files">How many files get another path.</param>
/// <param name="Separated">How many of those get a number or counter, because another track has the name the template gives.</param>
public sealed record LibraryMovePreview(int Files, int Separated, IReadOnlyList<LibraryMoveExample> Examples);

/// <summary>Paths below the destination folder.</summary>
public sealed record LibraryMoveExample(string From, string To);

/// <summary>
/// Moves built files to the path a new <see cref="LibraryPathTemplate"/> gives them. A file is moved, never
/// rebuilt, so what is in it stays as it is, and never onto a path that another song or any file on disk
/// has. Every move is saved on the song before it happens, and <see cref="RecoverAsync"/> finishes one that
/// was cut off. Files are moved only inside a library build run, so no build writes them meanwhile.
/// </summary>
public sealed class LibraryFileMover(
    MusicHoarderDbContext db,
    IDestinationPathResolver resolver,
    IAlbumIdentityReconciler albumIdentities,
    ILibraryDestinationCleaner destinationCleaner,
    IFileSystem fileSystem,
    IOptionsMonitor<MusicEnricherOptions> options,
    ILogger<LibraryFileMover> logger)
{
    private const int ExampleLimit = 5;

    /// <summary>What <see cref="IDestinationPathResolver.ResolvePath(SongMetadata, AlbumIdentity?, LibraryPathTemplate)"/>,
    /// <see cref="LibraryAlbumIdentities.Of"/> and <see cref="PlanAsync"/> read.</summary>
    private static readonly SongColumnSet Columns = new(
        nameof(SongMetadata.Id),
        nameof(SongMetadata.OwnerUserId),
        nameof(SongMetadata.SourcePath),
        nameof(SongMetadata.DestinationPath),
        nameof(SongMetadata.PreviousDestinationPath),
        nameof(SongMetadata.LibraryBuildStatus),
        nameof(SongMetadata.LibraryPathTemplate),
        nameof(SongMetadata.EnrichmentStatus),
        nameof(SongMetadata.IsUnreleased),
        nameof(SongMetadata.IsCompilation),
        nameof(SongMetadata.Title),
        nameof(SongMetadata.Artist),
        nameof(SongMetadata.AlbumArtist),
        nameof(SongMetadata.Album),
        nameof(SongMetadata.Year),
        nameof(SongMetadata.FileName),
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.TrackNumber),
        nameof(SongMetadata.DiscNumber),
        nameof(SongMetadata.TotalDiscs));

    /// <param name="Wanted">The path the template gives. <paramref name="To"/> differs from it when another track has that.</param>
    private sealed record Move(SongMetadata Song, string From, string To, string Wanted);

    /// <param name="Moves">In an order that frees each path before the file that needs it moves there.</param>
    /// <param name="InPlace">Songs whose file already has its path.</param>
    private sealed record Plan(List<Move> Moves, List<int> InPlace, LibraryFileNames Names);

    /// <summary>Whether a file may still have to move to the path of <paramref name="template"/>.</summary>
    public async Task<bool> HasWorkAsync(LibraryPathTemplate template, CancellationToken ct)
        => options.CurrentValue.StorageMode != StorageMode.Hosted && await Unmoved(template).AnyAsync(ct);

    /// <summary>What <see cref="MoveAsync"/> would do.</summary>
    public async Task<LibraryMovePreview> PreviewAsync(LibraryPathTemplate template, CancellationToken ct)
    {
        if (options.CurrentValue.StorageMode == StorageMode.Hosted)
            return new LibraryMovePreview(0, 0, []);

        var moves = (await PlanAsync(template, ct)).Moves;
        var separated = moves.Where(m => m.To != m.Wanted).ToList();
        var root = fileSystem.Path.GetFullPath(options.CurrentValue.DestinationDirectory);
        // One file of each folder shows more than one album does, and a name that needed a number is worth seeing.
        var examples = separated.Take(2)
            .Concat(moves.DistinctBy(m => Path.GetDirectoryName(m.From)))
            .Concat(moves)
            .Distinct()
            .Take(ExampleLimit)
            .OrderBy(m => m.From, StringComparer.OrdinalIgnoreCase)
            .Select(m => new LibraryMoveExample(Relative(m.From), Relative(m.To)))
            .ToList();
        return new LibraryMovePreview(moves.Count, separated.Count, examples);

        string Relative(string path) => fileSystem.Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    /// <returns>How many files were moved.</returns>
    public async Task<int> MoveAsync(LibraryPathTemplate template, CancellationToken ct)
    {
        if (!await HasWorkAsync(template, ct))
            return 0;

        var plan = await PlanAsync(template, ct);
        foreach (var ids in plan.InPlace.Chunk(500))
        {
            foreach (var song in await db.Songs.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToListAsync(ct))
                song.LibraryPathTemplate = template.Stored;
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        var moved = 0;
        foreach (var move in plan.Moves)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await TryMoveAsync(move, plan.Names, template, ct))
                    moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbUpdateException)
            {
                logger.LogWarning(ex, "Could not move {From} to {To} for song {SongId}; it stays where it is for now",
                    move.From, move.To, move.Song.Id);
            }
            db.ChangeTracker.Clear();
        }
        return moved;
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

            var moved = false;
            // Once the move was saved, a file at the old path is not this song's.
            if (song.RenamedAtUtc is null && fileSystem.File.Exists(from)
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
                moved = true;
            }

            await db.SaveChangesAsync(ct);
            if (moved)
                LeaveFolder(from, to);
            db.ChangeTracker.Clear();
        }
    }

    private IQueryable<SongMetadata> Unmoved(LibraryPathTemplate template)
    {
        var stored = template.Stored;
        return LibraryFiles().Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done && s.DestinationPath != null
            && s.PreviousDestinationPath == null && s.LibraryPathTemplate != stored);
    }

    private IQueryable<SongMetadata> LibraryFiles()
        => db.Songs.IgnoreQueryFilters().OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && (s.DestinationPath != null || s.PreviousDestinationPath != null));

    private async Task<Plan> PlanAsync(LibraryPathTemplate template, CancellationToken ct)
    {
        // Every library file, because any of them can have a path that a moving one asks for.
        var songs = await LibraryFiles()
            .OrderBy(s => s.DiscNumber ?? 1).ThenBy(s => s.TrackNumber).ThenBy(s => s.Id)
            .WithOnly(db, Columns)
            .ToListAsync(ct);
        var identities = await LibraryAlbumIdentities.ElectAsync(db, albumIdentities, options.CurrentValue, WellKnownUsers.OwnerId, ct);
        var playedElsewhere = await PathsPlayedAsSourceAsync(ct);
        var shared = await PathsOfMoreSongsAsync(ct);

        var names = new LibraryFileNames(resolver, template);
        foreach (var song in songs)
        {
            foreach (var path in new[] { song.DestinationPath, song.PreviousDestinationPath }.OfType<string>())
                names.Take(path, song.Id);
        }

        var inPlace = new List<int>();
        var waiting = new List<Move>();
        foreach (var song in songs)
        {
            // Anything else is about to be built, which names it.
            if (song.LibraryBuildStatus != LibraryBuildStatus.Done || song.DestinationPath is not { } from
                || song.PreviousDestinationPath is not null || song.LibraryPathTemplate == template.Stored
                || playedElsewhere[from].Any() || shared.Contains(from))
            {
                continue;
            }

            var wanted = resolver.ResolvePath(song, identities.Of(song), template);
            if (IsSameFile(from, wanted))
                inPlace.Add(song.Id);
            else
                waiting.Add(new Move(song, from, wanted, wanted));
        }

        // Every move can free the path another file waits for. What still waits when nothing moves any more
        // asks for a path that a track keeps, and gets another name.
        var moves = new List<Move>();
        var isUnknownFile = UnknownFiles(songs);
        while (waiting.Count > 0)
        {
            var before = waiting.Count;
            waiting = waiting.Where(m => !names.IsFree(m.Wanted, m.Song.Id) || isUnknownFile(m.Wanted) || !Add(m)).ToList();
            if (waiting.Count == before)
            {
                var next = waiting[0];
                waiting.RemoveAt(0);
                var to = names.Free(next.Wanted, next.Song, isUnknownFile: isUnknownFile);
                if (IsSameFile(next.From, to))
                    inPlace.Add(next.Song.Id);
                else
                    Add(next with { To = to });
            }
        }
        return new Plan(moves, inPlace, names);

        bool Add(Move move)
        {
            names.Release(move.From, move.Song.Id);
            names.Take(move.To, move.Song.Id);
            moves.Add(move);
            return true;
        }
    }

    // On a share that ignores case, a path that differs only in case is the file itself.
    private bool IsSameFile(string from, string to)
        => from == to || (string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && fileSystem.File.Exists(to));

    // Files on disk that no song has. Folders are listed once, since the library is often on a slow share.
    private Func<string, bool> UnknownFiles(IEnumerable<SongMetadata> songs)
    {
        var known = songs.SelectMany(s => new[] { s.DestinationPath, s.PreviousDestinationPath }).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var filesIn = new Dictionary<string, HashSet<string>>();
        return path =>
        {
            var folder = fileSystem.Path.GetDirectoryName(path)!;
            if (!filesIn.TryGetValue(folder, out var files))
            {
                files = fileSystem.Directory.Exists(folder)
                    ? fileSystem.Directory.EnumerateFiles(folder).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : [];
                filesIn[folder] = files;
            }
            return files.Contains(path) && !known.Contains(path);
        };
    }

    // A file that two rows point at, such as a retired copy that kept its path. Neither may take it along.
    private async Task<HashSet<string>> PathsOfMoreSongsAsync(CancellationToken ct)
    {
        var rows = await db.Songs.IgnoreQueryFilters()
            .Where(s => s.DeletedAtUtc == null && (s.DestinationPath != null || s.PreviousDestinationPath != null))
            .Select(s => new { s.Id, s.DestinationPath, s.PreviousDestinationPath })
            .ToListAsync(ct);
        return rows
            .SelectMany(r => new[] { r.DestinationPath, r.PreviousDestinationPath }.OfType<string>().Distinct())
            .GroupBy(path => path)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();
    }

    // A song in another library can play a library file as its source, and may spell the path in another
    // case on a share that ignores it. Moving the file would take it away from that song.
    private async Task<ILookup<string, int>> PathsPlayedAsSourceAsync(CancellationToken ct)
    {
        var root = options.CurrentValue.DestinationDirectory;
        var lowerRoot = root.ToLowerInvariant();
        return (await db.Songs.IgnoreQueryFilters()
                .Where(s => s.DeletedAtUtc == null && (s.SourcePath.StartsWith(root) || s.SourcePath.ToLower().StartsWith(lowerRoot)))
                .Select(s => new { s.Id, s.SourcePath })
                .ToListAsync(ct))
            .ToLookup(s => s.SourcePath, s => s.Id, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<bool> TryMoveAsync(Move move, LibraryFileNames names, LibraryPathTemplate template, CancellationToken ct)
    {
        var (_, from, to, _) = move;
        var songId = move.Song.Id;
        if (!fileSystem.File.Exists(from))
            return false;
        if (fileSystem.File.Exists(to))
        {
            // A file MusicHoarder does not know, or one whose own move failed. Both stay.
            var other = names.Free(move.Wanted, move.Song, isUnknownFile: path =>
                !string.Equals(path, from, StringComparison.OrdinalIgnoreCase) && fileSystem.File.Exists(path));
            logger.LogWarning("{To} is already a file in the library folder; song {SongId} gets {Other}", to, songId, other);
            names.Release(to, songId);
            names.Take(other, songId);
            to = other;
        }
        if (!IsInsideLibrary(to))
        {
            logger.LogWarning("Refusing to move {From} to {To}: outside the library folder", from, to);
            return false;
        }

        // Nobody links a song to the file while it moves.
        using var claim = await AudioAssetRegistry.ClaimAsync(ct);
        if (AudioAssetRegistry.IsRestampReserved(from))
            return false;

        // Read again: the song may have been reset or rebuilt since the plan.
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

        if (IsSameFile(from, to))
        {
            song.LibraryPathTemplate = template.Stored;
            await db.SaveChangesAsync(ct);
            return false;
        }

        song.PlanLibraryFileMove(to);
        await db.SaveChangesAsync(ct);

        await MoveStoredFileRecordAsync(from, to, ct);
        song.MarkLibraryFileMoved();
        song.LibraryPathTemplate = template.Stored;

        // From here on not cancellable: the file and the row change together.
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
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

        LeaveFolder(from, to);
        return true;
    }

    private bool IsInsideLibrary(string path)
    {
        var root = fileSystem.Path.GetFullPath(options.CurrentValue.DestinationDirectory).TrimEnd(fileSystem.Path.DirectorySeparatorChar);
        return fileSystem.Path.GetFullPath(path).StartsWith(root + fileSystem.Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    // An instance that ran in hosted storage registered library copies as stored files.
    private async Task MoveStoredFileRecordAsync(string from, string to, CancellationToken ct)
    {
        var stored = AudioAssetRegistry.NormalizePath(from);
        foreach (var asset in await db.AudioAssets.Where(a => a.PurgedAtUtc == null && a.StoragePath == stored).ToListAsync(ct))
            asset.StoragePath = AudioAssetRegistry.NormalizePath(to);
    }

    // The album's cover goes along with the first file, and the old folder goes once nothing but its cover
    // is left. The move itself is done and saved, so a failure here only costs a cover or an empty folder.
    private void LeaveFolder(string from, string to)
    {
        var oldFolder = fileSystem.Path.GetDirectoryName(from)!;
        var newFolder = fileSystem.Path.GetDirectoryName(to)!;
        if (oldFolder == newFolder)
            return;
        try
        {
            if (CoverIn(oldFolder) is { } cover && CoverIn(newFolder) is null)
                fileSystem.File.Copy(cover, fileSystem.Path.Combine(newFolder, fileSystem.Path.GetFileName(cover)));
            destinationCleaner.PruneFolder(oldFolder, options.CurrentValue.DestinationDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not take the cover from {From} to {To} or remove the emptied folder", oldFolder, newFolder);
        }
    }

    private string? CoverIn(string folder)
        => fileSystem.Directory.Exists(folder)
            ? fileSystem.Directory.EnumerateFiles(folder).FirstOrDefault(f =>
                fileSystem.Path.GetFileNameWithoutExtension(f).Equals("cover", StringComparison.OrdinalIgnoreCase)
                && CoverArtResolver.ImageExtensions.Contains(fileSystem.Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            : null;
}
