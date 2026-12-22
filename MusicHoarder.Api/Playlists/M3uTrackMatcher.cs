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
public sealed record M3uMatchResult(
    IReadOnlyList<M3uMatchedTrack> Matched,
    IReadOnlyList<M3uUnmatchedEntry> Unmatched,
    int DuplicateCount);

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
            return new M3uMatchResult([], [], 0);

        var scope = await scopeResolver.ResolveAsync(db, ct);
        var songs = await LoadScopedSongsAsync(db, scope, ct);

        if (songs.Count == 0)
        {
            var allUnmatched = entries
                .Select(e => new M3uUnmatchedEntry(e.Index, e.DisplayText, e.RawLocation))
                .ToList();
            return new M3uMatchResult([], allUnmatched, 0);
        }

        var indexed = songs.Select(s => new IndexedSong(s)).ToList();

        // Index by filename (case-insensitive) for O(1) path-suffix candidate lookup and exact filename matching.
        var byFileName = new Dictionary<string, List<IndexedSong>>(StringComparer.OrdinalIgnoreCase);
        // Also index by destination/source path leaf name in case DestinationPath was renamed on build.
        var byPathLeaf = new Dictionary<string, List<IndexedSong>>(StringComparer.OrdinalIgnoreCase);
        // Index by normalized (artist, title) for #EXTINF metadata fallback.
        var byArtistTitle = new Dictionary<(string Artist, string Title), ScopedSongCandidate>();
        var byAlbumArtistTitle = new Dictionary<(string Artist, string Title), ScopedSongCandidate>();

        foreach (var item in indexed)
        {
            var song = item.Song;

            if (!string.IsNullOrWhiteSpace(song.FileName))
                AddToBucket(byFileName, song.FileName, item);

            if (item.DestinationSegments.Count > 0)
                AddToBucket(byPathLeaf, item.DestinationSegments[^1], item);
            if (item.SourceSegments.Count > 0)
                AddToBucket(byPathLeaf, item.SourceSegments[^1], item);

            var normTitle = TitleNormalizer.NormalizeForSearch(song.Title);
            if (normTitle.Length > 0)
            {
                var normArtist = TitleNormalizer.NormalizeForSearch(song.Artist);
                if (normArtist.Length > 0)
                    byArtistTitle.TryAdd((normArtist, normTitle), song);

                var normAlbumArtist = TitleNormalizer.NormalizeForSearch(song.AlbumArtist);
                if (normAlbumArtist.Length > 0)
                    byAlbumArtistTitle.TryAdd((normAlbumArtist, normTitle), song);
            }
        }

        var matched = new List<M3uMatchedTrack>();
        var unmatched = new List<M3uUnmatchedEntry>();
        var seenSongIds = new HashSet<int>();
        var duplicateCount = 0;

        foreach (var entry in entries)
        {
            var found = MatchEntry(entry, byPathLeaf, byFileName, byArtistTitle, byAlbumArtistTitle);
            if (found is null)
            {
                unmatched.Add(new M3uUnmatchedEntry(entry.Index, entry.DisplayText, entry.RawLocation));
                continue;
            }

            var (song, reason) = found.Value;
            if (!seenSongIds.Add(song.Id))
            {
                duplicateCount++;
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

        return new M3uMatchResult(matched, unmatched, duplicateCount);
    }

    private static (ScopedSongCandidate Song, string Reason)? MatchEntry(
        ParsedM3uEntry entry,
        Dictionary<string, List<IndexedSong>> byPathLeaf,
        Dictionary<string, List<IndexedSong>> byFileName,
        Dictionary<(string Artist, string Title), ScopedSongCandidate> byArtistTitle,
        Dictionary<(string Artist, string Title), ScopedSongCandidate> byAlbumArtistTitle)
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

        // 3. Normalized #EXTINF artist + title.
        if (!string.IsNullOrWhiteSpace(entry.ExtInfArtist) && !string.IsNullOrWhiteSpace(entry.ExtInfTitle))
        {
            var normArtist = TitleNormalizer.NormalizeForSearch(entry.ExtInfArtist);
            var normTitle = TitleNormalizer.NormalizeForSearch(entry.ExtInfTitle);
            if (normArtist.Length > 0 && normTitle.Length > 0)
            {
                if (byArtistTitle.TryGetValue((normArtist, normTitle), out var byArtist))
                    return (byArtist, M3uMatchReasons.Metadata);
                if (byAlbumArtistTitle.TryGetValue((normArtist, normTitle), out var byAlbumArtist))
                    return (byAlbumArtist, M3uMatchReasons.Metadata);
            }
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

    private static void AddToBucket(Dictionary<string, List<IndexedSong>> map, string key, IndexedSong item)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        if (!list.Contains(item))
            list.Add(item);
    }

    private static async Task<List<ScopedSongCandidate>> LoadScopedSongsAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        CancellationToken ct)
    {
        var results = new List<ScopedSongCandidate>();
        var seenIds = new HashSet<int>();

        foreach (var slice in scope.Slices)
        {
            var query = scope.SongsFor(db, slice);
            if (slice.IsSelf)
                query = query.Where(s => !s.IsDuplicate);

            var sliceSongs = await query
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

            foreach (var song in sliceSongs)
            {
                if (seenIds.Add(song.Id))
                    results.Add(song);
            }
        }

        return results;
    }
}
