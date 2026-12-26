using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Assets;

/// <summary>Where an organized path's bytes live: the tagged library copy or a stored asset.</summary>
public enum LibraryManifestSource
{
    /// <summary>A file under <see cref="MusicEnricherOptions.DestinationDirectory"/>, written by a folder-mode build.</summary>
    Library,

    /// <summary>A file in the content store, named by its hash.</summary>
    Content,
}

/// <param name="OrganizedPath">Relative path in the organized tree, <c>Artist/Year - Album/NN - Title.ext</c>.</param>
/// <param name="SourcePath">Relative to the destination root or the content store, by <paramref name="Source"/>.</param>
public sealed record LibraryManifestEntry(string OrganizedPath, LibraryManifestSource Source, string SourcePath);

/// <summary>
/// A list of the library owner's built songs as an organized tree, written into the content store at
/// <c>.manifest/library.tsv</c>. In hosted storage new songs exist only as hash-named files, so a
/// backup of the store is not a library a person can browse; the manifest says which file is which
/// song, and a backup host rebuilds the tree from it (hardlinks cost no space). Songs a folder-mode
/// build copied keep their tagged library copy as the source; songs only hosted storage holds point
/// at their stored file. A song whose only file is outside both (an original registered in place)
/// is left out: it is in neither folder a backup pulls.
/// <para>
/// One line per song, tab-separated: organized path, <c>library</c> or <c>content</c>, source path.
/// Paths are relative and use forward slashes. The first line is a version comment.
/// </para>
/// </summary>
public sealed class LibraryManifestWriter(
    MusicHoarderDbContext db,
    IDestinationPathResolver paths,
    IAlbumIdentityReconciler albumIdentities,
    IOwnerLookupService owner,
    IOptions<MusicEnricherOptions> options,
    Settings.IRuntimeSettingsService runtimeSettings,
    ILogger<LibraryManifestWriter> logger)
{
    public const string Header = "# musichoarder library manifest v1: organized-path<TAB>library|content<TAB>source-path";
    public const string Folder = ".manifest";
    public const string FileName = "library.tsv";

    /// <summary>
    /// Every song column <see cref="BuildAsync"/>, <see cref="IdentityOf"/>, <see cref="EntryFor"/>,
    /// and <see cref="IDestinationPathResolver.ResolvePath(SongMetadata, AlbumIdentity?, TrackFileNameFormat)"/> read.
    /// Loading only these keeps the hourly hosted-mode manifest pass off TOASTed fingerprints, lyrics,
    /// and metadata JSON.
    /// </summary>
    private static readonly SongColumnSet ManifestSongColumns = new(
        nameof(SongMetadata.Id),
        nameof(SongMetadata.OwnerUserId),
        nameof(SongMetadata.DestinationPath),
        nameof(SongMetadata.AudioAssetId),
        nameof(SongMetadata.EnrichmentStatus),
        nameof(SongMetadata.IsUnreleased),
        nameof(SongMetadata.Extension),
        nameof(SongMetadata.FileName),
        nameof(SongMetadata.Title),
        nameof(SongMetadata.Artist),
        nameof(SongMetadata.AlbumArtist),
        nameof(SongMetadata.Album),
        nameof(SongMetadata.Year),
        nameof(SongMetadata.IsCompilation),
        nameof(SongMetadata.TrackNumber),
        nameof(SongMetadata.DiscNumber),
        nameof(SongMetadata.TotalDiscs));

    public async Task<IReadOnlyList<LibraryManifestEntry>> BuildAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var fileNameFormat = (await runtimeSettings.GetAsync(ct)).TrackFileNameFormat;
        var destination = IndexService.NormalizeRootPrefix(opts.DestinationDirectory);
        var store = string.IsNullOrWhiteSpace(opts.ResolvedContentStoreDirectory)
            ? null
            : IndexService.NormalizeRootPrefix(opts.ResolvedContentStoreDirectory);
        var ownerId = owner.OwnerUserId;

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && s.LibraryBuildStatus == LibraryBuildStatus.Done)
            .OrderBy(s => s.Id)
            .WithOnly(db, ManifestSongColumns)
            .ToListAsync(ct);

        Dictionary<int, string>? assetPaths = null;
        if (store is not null && songs.Any(s =>
                s.AudioAssetId is not null
                && (Normalize(s.DestinationPath) is not { } copy
                    || !copy.StartsWith(destination, StringComparison.Ordinal))))
        {
            assetPaths = await db.AudioAssets
                .AsNoTracking()
                .Where(a => a.PurgedAtUtc == null)
                .Select(a => new { a.Id, a.StoragePath })
                .ToDictionaryAsync(a => a.Id, a => a.StoragePath, ct);
        }

        var identities = opts.EnableAlbumIdentityReconciliation
            ? await ElectAlbumIdentitiesAsync(ownerId, ct)
            : new Dictionary<AlbumGroupKey, AlbumIdentity>();

        var entries = new List<LibraryManifestEntry>(songs.Count);
        // Case-insensitive: the backup may sit on a case-insensitive share, where two names that differ
        // only in case are one file.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var song in songs)
        {
            var storedAssetPath = song.AudioAssetId is { } assetId && assetPaths is not null
                && assetPaths.TryGetValue(assetId, out var path)
                ? path
                : null;
            var entry = EntryFor(song, storedAssetPath, destination, store, IdentityOf(song, identities), fileNameFormat);
            if (entry is null)
                continue;
            entries.Add(entry with { OrganizedPath = Unique(entry.OrganizedPath, song.Id, taken) });
        }
        return [.. entries.OrderBy(e => e.OrganizedPath, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The album identity a folder-mode build would elect for each logical album, over all its matched
    /// tracks, so a hosted album lands in the one folder the build would have used.
    /// </summary>
    private async Task<Dictionary<AlbumGroupKey, AlbumIdentity>> ElectAlbumIdentitiesAsync(Guid ownerId, CancellationToken ct)
    {
        var members = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && !s.IsSynthetic
                && !s.IsDuplicate && !s.IsUnreleased && s.EnrichmentStatus == EnrichmentStatus.Matched)
            .WithOnly(db, LibraryBuilderService.AlbumElectionColumns)
            .ToListAsync(ct);
        return members
            .Select(s => (Key: AlbumGroupKey.For(s), Song: s))
            .Where(x => x.Key is not null)
            .GroupBy(x => x.Key!, x => x.Song)
            .ToDictionary(g => g.Key, g => albumIdentities.Reconcile(g.ToList()));
    }

    private static AlbumIdentity? IdentityOf(SongMetadata song, Dictionary<AlbumGroupKey, AlbumIdentity> identities)
    {
        if (identities.Count == 0 || song.EnrichmentStatus != EnrichmentStatus.Matched || song.IsUnreleased)
            return null;
        return AlbumGroupKey.For(song) is { } key && identities.TryGetValue(key, out var identity) ? identity : null;
    }

    private LibraryManifestEntry? EntryFor(SongMetadata song, string? storedAssetPath, string destination, string? store, AlbumIdentity? identity, TrackFileNameFormat fileNameFormat)
    {
        var copy = Normalize(song.DestinationPath);
        if (copy is not null && copy.StartsWith(destination, StringComparison.Ordinal))
        {
            var relative = copy[destination.Length..];
            return new LibraryManifestEntry(relative, LibraryManifestSource.Library, relative);
        }

        var stored = Normalize(storedAssetPath);
        if (store is null || stored is null || !stored.StartsWith(store, StringComparison.Ordinal))
            return null;

        var organized = Normalize(paths.ResolvePath(song, identity, fileNameFormat))!;
        if (!organized.StartsWith(destination, StringComparison.Ordinal))
            return null;
        organized = organized[destination.Length..];
        // The resolver names the file with the song's extension; the stored file's is the one that is true.
        // Only that suffix is swapped, so a title with a dot in it keeps its whole name.
        var songExtension = string.IsNullOrEmpty(song.Extension) || song.Extension.StartsWith('.')
            ? song.Extension ?? string.Empty
            : "." + song.Extension;
        if (songExtension.Length > 0 && organized.EndsWith(songExtension, StringComparison.OrdinalIgnoreCase))
            organized = organized[..^songExtension.Length];
        organized += Path.GetExtension(stored);
        return new LibraryManifestEntry(organized, LibraryManifestSource.Content, stored[store.Length..]);
    }

    private static string? Normalize(string? path) => path?.Replace('\\', '/');

    /// <summary>Two songs can resolve to one path; the later one gets its id in the name, and a counter if even that is taken.</summary>
    private static string Unique(string path, int songId, HashSet<string> taken)
    {
        if (taken.Add(path))
            return path;
        var extension = Path.GetExtension(path);
        var stem = path[..^extension.Length];
        for (var n = 1; ; n++)
        {
            var unique = n == 1 ? $"{stem} [{songId}]{extension}" : $"{stem} [{songId}-{n}]{extension}";
            if (taken.Add(unique))
                return unique;
        }
    }

    /// <summary>The manifest's text. Paths holding a tab or a line break cannot be listed and are skipped.</summary>
    public static string Render(IEnumerable<LibraryManifestEntry> entries)
    {
        var text = new StringBuilder(Header).Append('\n');
        foreach (var e in entries)
        {
            if (e.OrganizedPath.AsSpan().IndexOfAny('\t', '\n', '\r') >= 0 || e.SourcePath.AsSpan().IndexOfAny('\t', '\n', '\r') >= 0)
                continue;
            var source = e.Source == LibraryManifestSource.Library ? "library" : "content";
            text.Append(e.OrganizedPath).Append('\t').Append(source).Append('\t').Append(e.SourcePath).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>Writes the manifest into the content store, through a temporary name. False when nothing changed.</summary>
    public async Task<bool> WriteAsync(CancellationToken ct)
    {
        var store = options.Value.ResolvedContentStoreDirectory;
        if (string.IsNullOrWhiteSpace(store))
            return false;

        var text = Render(await BuildAsync(ct));
        var folder = Path.Combine(store, Folder);
        var target = Path.Combine(folder, FileName);
        if (File.Exists(target) && await File.ReadAllTextAsync(target, ct) == text)
            return false;

        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{FileName}.{Guid.NewGuid():N}.tmp");
        var bytes = new UTF8Encoding(false).GetBytes(text);
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        logger.LogInformation("Wrote the library manifest ({Bytes} bytes) to {Path}", bytes.Length, target);
        return true;
    }
}

/// <summary>
/// Rewrites the library manifest every <see cref="MusicEnricherOptions.LibraryManifestIntervalMinutes"/>
/// in hosted storage. Folder mode needs none: its destination tree already is the organized library.
/// Reports under the Stored files job.
/// </summary>
public sealed class LibraryManifestBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<MusicEnricherOptions> options,
    BackgroundWorkStatus status,
    ILogger<LibraryManifestBackgroundService> logger) : BackgroundService
{
    internal const string Source = "library-manifest";
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.StorageMode != StorageMode.Hosted)
            return;

        var delay = InitialDelay;
        status.Idle(BackgroundJobIds.AudioAssets, DateTime.UtcNow + delay, source: Source);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!await BackgroundDelay.DelayAsync(delay, stoppingToken))
                return;

            delay = TimeSpan.FromMinutes(options.Value.LibraryManifestIntervalMinutes);
            status.Working(BackgroundJobIds.AudioAssets, Source);
            try
            {
                using var scope = scopeFactory.CreateScope();
                var changed = await scope.ServiceProvider.GetRequiredService<LibraryManifestWriter>().WriteAsync(stoppingToken);
                status.Idle(BackgroundJobIds.AudioAssets, DateTime.UtcNow + delay, worked: changed, source: Source);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Writing the library manifest failed");
                status.Failing(BackgroundJobIds.AudioAssets, ex, DateTime.UtcNow + delay, Source);
            }
        }
    }
}
