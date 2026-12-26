using MusicHoarder.Api.Spotify;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Playlists;

/// <summary>Why a parsed M3U entry matched a library song.</summary>
public static class M3uMatchReasons
{
    public const string Path = "path";
    public const string FileName = "filename";
    public const string Metadata = "metadata";
}

/// <summary>One matched track in an M3U import preview (never carries server disk paths).</summary>
public sealed record M3uMatchedTrack(
    int SongId,
    string Title,
    string Artist,
    string? Album,
    int? DurationSeconds,
    string MatchReason,
    int SourceIndex);

/// <summary>One parsed entry that did not match any track visible in the caller's library scope.</summary>
public sealed record M3uUnmatchedEntry(
    int SourceIndex,
    string DisplayText,
    string RawLocation);

/// <summary>Outcome of matching parsed M3U entries against the caller's scoped library.</summary>
/// <param name="Repeats">The entries counted by <paramref name="DuplicateCount"/>, by their index.</param>
public sealed record M3uMatchResult(
    IReadOnlyList<M3uMatchedTrack> Matched,
    IReadOnlyList<M3uUnmatchedEntry> Unmatched,
    int DuplicateCount,
    IReadOnlyList<int> Repeats);

public interface IM3uTrackMatcher
{
    /// <summary>
    /// Matches parsed M3U entries against songs visible to the caller through
    /// <see cref="ILibraryScopeResolver"/> in strict order:
    /// <list type="number">
    /// <item>Normalized path suffix against <see cref="SongMetadata.DestinationPath"/> or <see cref="SongMetadata.SourcePath"/>.</item>
    /// <item>Exact <see cref="SongMetadata.FileName"/>.</item>
    /// <item>Normalized <c>#EXTINF</c> artist + title.</item>
    /// </list>
    /// Preserves source order and skips repeated matches to the same library song.
    /// </summary>
    Task<M3uMatchResult> MatchAsync(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IReadOnlyList<ParsedM3uEntry> entries,
        CancellationToken ct = default);
}

public sealed class M3uTrackMatcher : IM3uTrackMatcher
{
    internal const int KeyBatchSize = 500;

    private sealed record ScopedSongCandidate(
        int Id,
        string SourcePath,
        string? DestinationPath,
        string FileName,
        string? Artist,
        string? AlbumArtist,
        string? Title,
        string? Album,
        int? DurationSeconds);

    private sealed class IndexedSong(ScopedSongCandidate song)
    {
        public ScopedSongCandidate Song { get; } = song;
        public IReadOnlyList<string> DestinationSegments { get; } =
            M3uPlaylistParser.SplitNormalizedPathSegments(song.DestinationPath);
        public IReadOnlyList<string> SourceSegments { get; } =
            M3uPlaylistParser.SplitNormalizedPathSegments(song.SourcePath);
    }

    public async Task<M3uMatchResult> MatchAsync(
        MusicHoarderDbContext db,
        ILibraryScopeResolver scopeResolver,
        IReadOnlyList<ParsedM3uEntry> entries,
        CancellationToken ct = default)
    {
        if (entries.Count == 0)
            return new M3uMatchResult([], [], 0, []);

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var resolved = new (ScopedSongCandidate Song, string Reason)?[entries.Count];

        // Pass 1: query only songs whose indexed NormalizedFileName or NormalizedDestinationFileName
        // matches a filename from the playlist, then resolve Rule 1 (path suffix) and Rule 2 (filename).
        var targetFileNames = entries
            .Where(e => !string.IsNullOrEmpty(e.FileName))
            .Select(e => SongMetadata.ComputeNormalizedFileName(e.FileName))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (targetFileNames.Length > 0)
        {
            var fileNameSongs = await LoadScopedSongsByFileNamesAsync(db, scope, targetFileNames, ct);
            if (fileNameSongs.Count > 0)
            {
                var byFileName = new Dictionary<string, List<IndexedSong>>(StringComparer.OrdinalIgnoreCase);
                var byPathLeaf = new Dictionary<string, List<IndexedSong>>(StringComparer.OrdinalIgnoreCase);

                foreach (var song in fileNameSongs)
                {
                    var item = new IndexedSong(song);
                    if (!string.IsNullOrWhiteSpace(song.FileName))
                        AddToBucket(byFileName, song.FileName, item);
                    if (item.DestinationSegments.Count > 0)
                        AddToBucket(byPathLeaf, item.DestinationSegments[^1], item);
                    if (item.SourceSegments.Count > 0)
                        AddToBucket(byPathLeaf, item.SourceSegments[^1], item);
                }

                for (var i = 0; i < entries.Count; i++)
                    resolved[i] = MatchByPathOrFileName(entries[i], byPathLeaf, byFileName);
            }
        }

        // Pass 2: only for entries still unmatched after pass 1, query songs whose indexed
        // NormalizedTitleKey matches a normalized #EXTINF title, then verify Artist / AlbumArtist.
        List<(int EntryIndex, string NormArtist, string NormTitle)>? metadataCandidates = null;
        HashSet<string>? targetTitleKeys = null;

        for (var i = 0; i < entries.Count; i++)
        {
            if (resolved[i] is not null)
                continue;

            var entry = entries[i];
            if (string.IsNullOrWhiteSpace(entry.ExtInfArtist) || string.IsNullOrWhiteSpace(entry.ExtInfTitle))
                continue;

            var normArtist = TitleNormalizer.NormalizeForSearch(entry.ExtInfArtist);
            var normTitle = TitleNormalizer.NormalizeForSearch(entry.ExtInfTitle);
            if (normArtist.Length == 0 || normTitle.Length == 0)
                continue;

            (metadataCandidates ??= []).Add((i, normArtist, normTitle));
            (targetTitleKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(SongMetadata.ComputeNormalizedTitleKey(entry.ExtInfTitle));
        }

        if (targetTitleKeys is { Count: > 0 } && metadataCandidates is not null)
        {
            var titleSongs = await LoadScopedSongsByTitleKeysAsync(db, scope, [.. targetTitleKeys], ct);
            if (titleSongs.Count > 0)
            {
                var byArtistTitle = new Dictionary<(string Artist, string Title), List<ScopedSongCandidate>>();
                var byAlbumArtistTitle = new Dictionary<(string Artist, string Title), List<ScopedSongCandidate>>();

                foreach (var song in titleSongs)
                {
                    var normTitle = TitleNormalizer.NormalizeForSearch(song.Title);
                    if (normTitle.Length == 0)
                        continue;

                    var normArtist = TitleNormalizer.NormalizeForSearch(song.Artist);
                    if (normArtist.Length > 0)
                        AddToBucket(byArtistTitle, (normArtist, normTitle), song);

                    var normAlbumArtist = TitleNormalizer.NormalizeForSearch(song.AlbumArtist);
                    if (normAlbumArtist.Length > 0)
                        AddToBucket(byAlbumArtistTitle, (normAlbumArtist, normTitle), song);
                }

                foreach (var (entryIndex, normArtist, normTitle) in metadataCandidates)
                {
                    // The normalized title drops brackets, so a live or remix line would get the studio song.
                    var version = SpotifyTrackLibraryMatcher.VersionedTitle(entries[entryIndex].ExtInfTitle);
                    bool SameVersion(ScopedSongCandidate song) => SpotifyTrackLibraryMatcher.VersionedTitle(song.Title) == version;
                    if (byArtistTitle.GetValueOrDefault((normArtist, normTitle))?.FirstOrDefault(SameVersion) is { } byArtist)
                        resolved[entryIndex] = (byArtist, M3uMatchReasons.Metadata);
                    else if (byAlbumArtistTitle.GetValueOrDefault((normArtist, normTitle))?.FirstOrDefault(SameVersion) is { } byAlbumArtist)
                        resolved[entryIndex] = (byAlbumArtist, M3uMatchReasons.Metadata);
                }
            }
        }

        var matched = new List<M3uMatchedTrack>();
        var unmatched = new List<M3uUnmatchedEntry>();
        var seenSongIds = new HashSet<int>();
        var repeats = new List<int>();

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var found = resolved[i];
            if (found is null)
            {
                unmatched.Add(new M3uUnmatchedEntry(entry.Index, entry.DisplayText, entry.RawLocation));
                continue;
            }

            var (song, reason) = found.Value;
            if (!seenSongIds.Add(song.Id))
            {
                repeats.Add(entry.Index);
                continue;
            }

            matched.Add(new M3uMatchedTrack(
                SongId: song.Id,
                Title: !string.IsNullOrWhiteSpace(song.Title) ? song.Title : song.FileName,
                Artist: !string.IsNullOrWhiteSpace(song.Artist)
                    ? song.Artist
                    : (!string.IsNullOrWhiteSpace(song.AlbumArtist) ? song.AlbumArtist : "Unknown Artist"),
                Album: song.Album,
                DurationSeconds: song.DurationSeconds,
                MatchReason: reason,
                SourceIndex: entry.Index));
        }

        return new M3uMatchResult(matched, unmatched, repeats.Count, repeats);
    }

    private static (ScopedSongCandidate Song, string Reason)? MatchByPathOrFileName(
        ParsedM3uEntry entry,
        Dictionary<string, List<IndexedSong>> byPathLeaf,
        Dictionary<string, List<IndexedSong>> byFileName)
    {
        // 1. Normalized path suffix against DestinationPath or SourcePath (requires >= 2 segments so
        //    bare file names fall through to rule 2).
        if (entry.PathSegments.Count >= 2
            && !string.IsNullOrEmpty(entry.FileName)
            && byPathLeaf.TryGetValue(entry.FileName, out var pathCandidates))
        {
            ScopedSongCandidate? bestSong = null;
            var bestDepth = 1; // must be >= 2
            var bestIsDestination = false;

            foreach (var candidate in pathCandidates)
            {
                var destDepth = MatchingSuffixDepth(entry.PathSegments, candidate.DestinationSegments);
                if (IsBetterPathMatch(destDepth, isDestination: true, candidate.Song.Id, bestDepth, bestIsDestination, bestSong?.Id))
                {
                    bestDepth = destDepth;
                    bestIsDestination = true;
                    bestSong = candidate.Song;
                }

                var sourceDepth = MatchingSuffixDepth(entry.PathSegments, candidate.SourceSegments);
                if (IsBetterPathMatch(sourceDepth, isDestination: false, candidate.Song.Id, bestDepth, bestIsDestination, bestSong?.Id))
                {
                    bestDepth = sourceDepth;
                    bestIsDestination = false;
                    bestSong = candidate.Song;
                }
            }

            if (bestSong is not null)
                return (bestSong, M3uMatchReasons.Path);
        }

        // 2. Exact SongMetadata.FileName (case-insensitive, preferring exact case when multiple exist).
        if (!string.IsNullOrEmpty(entry.FileName)
            && byFileName.TryGetValue(entry.FileName, out var fileNameCandidates)
            && fileNameCandidates.Count > 0)
        {
            var exactCase = fileNameCandidates.FirstOrDefault(
                c => string.Equals(c.Song.FileName, entry.FileName, StringComparison.Ordinal));
            return ((exactCase ?? fileNameCandidates[0]).Song, M3uMatchReasons.FileName);
        }

        return null;
    }

    private static bool IsBetterPathMatch(
        int candidateDepth,
        bool isDestination,
        int candidateId,
        int bestDepth,
        bool bestIsDestination,
        int? bestId)
    {
        if (candidateDepth < 2)
            return false;
        if (bestId is null)
            return true;
        if (candidateDepth != bestDepth)
            return candidateDepth > bestDepth;
        if (isDestination != bestIsDestination)
            return isDestination;
        return candidateId < bestId.Value;
    }

    private static int MatchingSuffixDepth(IReadOnlyList<string> entrySegments, IReadOnlyList<string> songSegments)
    {
        var depth = 0;
        var ei = entrySegments.Count - 1;
        var si = songSegments.Count - 1;
        while (ei >= 0 && si >= 0)
        {
            if (!string.Equals(entrySegments[ei], songSegments[si], StringComparison.OrdinalIgnoreCase))
                break;
            depth++;
            ei--;
            si--;
        }
        return depth;
    }

    private static void AddToBucket<TKey, TItem>(Dictionary<TKey, List<TItem>> map, TKey key, TItem item) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        if (!list.Contains(item))
            list.Add(item);
    }

    private static Task<List<ScopedSongCandidate>> LoadScopedSongsByFileNamesAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        string[] normalizedFileNames,
        CancellationToken ct) =>
        LoadScopedSongsAsync(
            db,
            scope,
            normalizedFileNames,
            static (query, batch) => query.Where(s =>
                (s.NormalizedFileName != null && batch.Contains(s.NormalizedFileName))
                || (s.NormalizedDestinationFileName != null && batch.Contains(s.NormalizedDestinationFileName))),
            ct);

    private static Task<List<ScopedSongCandidate>> LoadScopedSongsByTitleKeysAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        string[] normalizedTitleKeys,
        CancellationToken ct) =>
        LoadScopedSongsAsync(
            db,
            scope,
            normalizedTitleKeys,
            static (query, batch) => query.Where(s =>
                s.NormalizedTitleKey != null && batch.Contains(s.NormalizedTitleKey)),
            ct);

    private static async Task<List<ScopedSongCandidate>> LoadScopedSongsAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        string[] keys,
        Func<IQueryable<SongMetadata>, string[], IQueryable<SongMetadata>> applyFilter,
        CancellationToken ct)
    {
        if (keys.Length == 0)
            return [];

        var results = new List<ScopedSongCandidate>();
        var seenIds = new HashSet<int>();
        var batches = keys.Chunk(KeyBatchSize).ToArray();

        foreach (var slice in scope.Slices)
        {
            var baseQuery = scope.SongsFor(db, slice);
            if (slice.IsSelf)
                baseQuery = baseQuery.Where(s => !s.IsDuplicate);

            var sliceSongs = batches.Length > 1 ? new List<ScopedSongCandidate>() : null;

            foreach (var batch in batches)
            {
                var batchSongs = await applyFilter(baseQuery, batch)
                    .OrderBy(s => s.Id)
                    .Select(s => new ScopedSongCandidate(
                        s.Id,
                        s.SourcePath,
                        s.DestinationPath,
                        s.FileName,
                        s.Artist,
                        s.AlbumArtist,
                        s.Title,
                        s.Album,
                        s.DurationSeconds))
                    .ToListAsync(ct);

                foreach (var song in batchSongs)
                {
                    if (!seenIds.Add(song.Id))
                        continue;

                    if (sliceSongs is not null)
                        sliceSongs.Add(song);
                    else
                        results.Add(song);
                }
            }

            if (sliceSongs is { Count: > 0 })
            {
                // Preserve exact per-slice Id ascending tie-breaking when a slice spanned multiple key batches.
                sliceSongs.Sort(static (a, b) => a.Id.CompareTo(b.Id));
                results.AddRange(sliceSongs);
            }
        }

        return results;
    }
}
