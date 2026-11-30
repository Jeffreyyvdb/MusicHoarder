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
    IOwnerLookupService owner,
    IOptions<MusicEnricherOptions> options,
    ILogger<LibraryManifestWriter> logger)
{
    public const string Header = "# musichoarder library manifest v1: organized-path<TAB>library|content<TAB>source-path";
    public const string Folder = ".manifest";
    public const string FileName = "library.tsv";

    public async Task<IReadOnlyList<LibraryManifestEntry>> BuildAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var destination = IndexService.NormalizeRootPrefix(opts.DestinationDirectory);
        var store = string.IsNullOrWhiteSpace(opts.ResolvedContentStoreDirectory)
            ? null
            : IndexService.NormalizeRootPrefix(opts.ResolvedContentStoreDirectory);
        var ownerId = owner.OwnerUserId;

        var songs = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(s => s.AudioAsset)
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && s.LibraryBuildStatus == LibraryBuildStatus.Done)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var entries = new List<LibraryManifestEntry>(songs.Count);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var song in songs)
        {
            var entry = EntryFor(song, destination, store);
            if (entry is null)
                continue;
            entries.Add(entry with { OrganizedPath = Unique(entry.OrganizedPath, song.Id, taken) });
        }
        return [.. entries.OrderBy(e => e.OrganizedPath, StringComparer.Ordinal)];
    }

    private LibraryManifestEntry? EntryFor(SongMetadata song, string destination, string? store)
    {
        var copy = Normalize(song.DestinationPath);
        if (copy is not null && copy.StartsWith(destination, StringComparison.Ordinal))
        {
            var relative = copy[destination.Length..];
            return new LibraryManifestEntry(relative, LibraryManifestSource.Library, relative);
        }

        var stored = Normalize(song.AudioAsset is { PurgedAtUtc: null } asset ? asset.StoragePath : null);
        if (store is null || stored is null || !stored.StartsWith(store, StringComparison.Ordinal))
            return null;

        var organized = Normalize(paths.ResolvePath(song))!;
        if (!organized.StartsWith(destination, StringComparison.Ordinal))
            return null;
        organized = organized[destination.Length..];
        var extension = Path.GetExtension(stored);
        if (!string.IsNullOrEmpty(extension))
            organized = Path.ChangeExtension(organized, extension).Replace('\\', '/');
        return new LibraryManifestEntry(organized, LibraryManifestSource.Content, stored[store.Length..]);
    }

    private static string? Normalize(string? path) => path?.Replace('\\', '/');

    /// <summary>Two songs can resolve to one path; the later one gets its id in the name.</summary>
    private static string Unique(string path, int songId, HashSet<string> taken)
    {
        if (taken.Add(path))
            return path;
        var extension = Path.GetExtension(path);
        var unique = $"{path[..^extension.Length]} [{songId}]{extension}";
        taken.Add(unique);
        return unique;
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
        await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), ct);
        File.Move(temporary, target, overwrite: true);
        logger.LogInformation("Wrote the library manifest ({Bytes} bytes) to {Path}", text.Length, target);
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
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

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
