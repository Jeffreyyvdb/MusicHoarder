using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Playlists;

/// <summary>
/// Lightweight projection of a song for smart playlist evaluation and preview — carries only the
/// scalar metadata and caller-scoped listening state columns needed by rule predicates and sorting,
/// avoiding TOASTed blobs (fingerprints, lyrics, tag snapshots).
/// </summary>
public sealed record SmartTrackRow(
    int Id,
    string? Title,
    string? Artist,
    string? Album,
    string? Genre,
    int? Year,
    int? DurationSeconds,
    DateTime? AcquiredAtUtc,
    DateTime IndexedAtUtc,
    DateTime? LikedAtUtc,
    int PlayCount,
    DateTime? LastPlayedAtUtc);

public sealed record SmartPlaylistEvaluationResult(
    IReadOnlyList<int> SongIds,
    int TotalMatchCount,
    IReadOnlyList<SmartTrackRow> SampleTracks);

/// <summary>
/// Evaluates validated <see cref="SmartPlaylistRules"/> dynamically against either a caller's
/// <see cref="ILibraryScope"/> (merging <see cref="SongMetadata"/> listening columns for owned
/// songs with <see cref="UserSongState"/> for granted songs) or a library owner's own live songs
/// (for <see cref="LibraryPlaylistExporter"/>).
/// </summary>
public static class SmartPlaylistEvaluator
{
    public const int DefaultSampleLimit = 25;

    /// <summary>
    /// Loads the caller's entire playable library snapshot once (owned non-deleted, non-duplicate
    /// songs plus granted slices merged with the caller's own <see cref="UserSongState"/>). Reused
    /// across multiple smart playlists in a single <c>ListPlaylists</c> request.
    /// </summary>
    public static async Task<IReadOnlyList<SmartTrackRow>> LoadCandidatesForScopeAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        Guid callerId,
        CancellationToken ct)
    {
        var self = scope.Slices.First(s => s.IsSelf);
        var ownRows = await scope.SongsFor(db, self)
            .Where(s => !s.IsDuplicate)
            .Select(s => new SmartTrackRow(
                s.Id,
                s.Title ?? s.FileName,
                s.Artist ?? s.AlbumArtist,
                s.Album,
                s.Genre,
                s.Year,
                s.DurationSeconds ?? s.DurationMs / 1000,
                s.AcquiredAtUtc,
                s.IndexedAtUtc,
                s.LikedAtUtc,
                s.PlayCount,
                s.LastPlayedAtUtc))
            .ToListAsync(ct);

        if (scope.GrantedSlices.Count == 0)
            return ownRows;

        var grantedRaw = new List<ProjectedGrantedSong>();
        foreach (var slice in scope.GrantedSlices)
        {
            // ScopeSongs already excludes soft-deleted, duplicate, and synthetic rows.
            // Never read grantor's LikedAtUtc / PlayCount / LastPlayedAtUtc from SongMetadata.
            var sliceRows = await scope.SongsFor(db, slice)
                .Select(s => new ProjectedGrantedSong(
                    s.Id,
                    s.Title ?? s.FileName,
                    s.Artist ?? s.AlbumArtist,
                    s.Album,
                    s.Genre,
                    s.Year,
                    s.DurationSeconds ?? s.DurationMs / 1000,
                    s.AcquiredAtUtc,
                    s.IndexedAtUtc))
                .ToListAsync(ct);
            grantedRaw.AddRange(sliceRows);
        }

        if (grantedRaw.Count == 0)
            return ownRows;

        var grantedIds = grantedRaw.Select(r => r.Id).Distinct().ToList();
        var states = callerId == Guid.Empty
            ? new Dictionary<int, UserSongState>()
            : await db.UserSongStates.AsNoTracking()
                .Where(u => u.UserId == callerId && grantedIds.Contains(u.SongId))
                .ToDictionaryAsync(u => u.SongId, ct);

        var combined = new List<SmartTrackRow>(ownRows.Count + grantedRaw.Count);
        var seen = new HashSet<int>(ownRows.Count + grantedRaw.Count);
        foreach (var row in ownRows)
        {
            if (seen.Add(row.Id))
                combined.Add(row);
        }

        foreach (var row in grantedRaw)
        {
            if (!seen.Add(row.Id))
                continue;
            states.TryGetValue(row.Id, out var state);
            combined.Add(new SmartTrackRow(
                row.Id,
                row.Title,
                row.Artist,
                row.Album,
                row.Genre,
                row.Year,
                row.DurationSeconds,
                row.AcquiredAtUtc,
                row.IndexedAtUtc,
                state?.LikedAtUtc,
                state?.PlayCount ?? 0,
                state?.LastPlayedAtUtc));
        }

        return combined;
    }

    /// <summary>
    /// Loads a library owner's own live, non-duplicate songs outside an HTTP request (for
    /// <see cref="LibraryPlaylistExporter"/>).
    /// </summary>
    public static async Task<IReadOnlyList<SmartTrackRow>> LoadCandidatesForOwnerAsync(
        MusicHoarderDbContext db,
        Guid ownerId,
        CancellationToken ct)
    {
        return await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null && !s.IsDuplicate)
            .Select(s => new SmartTrackRow(
                s.Id,
                s.Title ?? s.FileName,
                s.Artist ?? s.AlbumArtist,
                s.Album,
                s.Genre,
                s.Year,
                s.DurationSeconds ?? s.DurationMs / 1000,
                s.AcquiredAtUtc,
                s.IndexedAtUtc,
                s.LikedAtUtc,
                s.PlayCount,
                s.LastPlayedAtUtc))
            .ToListAsync(ct);
    }

    public static SmartPlaylistEvaluationResult Evaluate(
        IReadOnlyList<SmartTrackRow> candidates,
        SmartPlaylistRules rules,
        DateTime utcNow,
        int sampleLimit = DefaultSampleLimit)
    {
        var matched = new List<SmartTrackRow>();
        foreach (var track in candidates)
        {
            if (MatchesGroup(track, rules.Root.Match, rules.Root.Rules, utcNow))
                matched.Add(track);
        }

        var sorted = ApplySort(matched, rules.SortBy, rules.SortDirection);
        var cap = Math.Min(rules.Limit ?? SmartPlaylistLimits.MaxResultLimit, SmartPlaylistLimits.MaxResultLimit);
        var limited = sorted.Take(cap).ToList();
        var songIds = limited.Select(t => t.Id).ToList();
        var samples = sampleLimit > 0 ? limited.Take(sampleLimit).ToList() : [];

        return new SmartPlaylistEvaluationResult(songIds, limited.Count, samples);
    }

    private static bool MatchesGroup(
        SmartTrackRow track,
        string? match,
        IReadOnlyList<SmartRuleNode>? nodes,
        DateTime utcNow)
    {
        if (nodes is null || nodes.Count == 0)
            return false;

        var isAll = string.Equals(match, "all", StringComparison.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            var result = string.Equals(node.Type, "group", StringComparison.OrdinalIgnoreCase)
                ? MatchesGroup(track, node.Match, node.Rules, utcNow)
                : MatchesCondition(track, node, utcNow);

            if (isAll && !result) return false;
            if (!isAll && result) return true;
        }
        return isAll;
    }

    private static bool MatchesCondition(SmartTrackRow track, SmartRuleNode node, DateTime utcNow)
    {
        if (string.IsNullOrEmpty(node.Field) || string.IsNullOrEmpty(node.Operator))
            return false;

        return node.Field switch
        {
            "genre" => MatchesGenre(track.Genre, node.Operator, node.Value),
            "artist" => MatchesString(track.Artist, node.Operator, node.Value),
            "album" => MatchesString(track.Album, node.Operator, node.Value),
            "title" => MatchesString(track.Title, node.Operator, node.Value),
            "year" => MatchesNullableInt(track.Year, node.Operator, node.Value),
            "durationSeconds" => MatchesNullableInt(track.DurationSeconds, node.Operator, node.Value),
            "playCount" => MatchesNullableInt(track.PlayCount, node.Operator, node.Value),
            "acquiredAtUtc" => MatchesDate(track.AcquiredAtUtc, node.Operator, node.Value, utcNow),
            "indexedAtUtc" => MatchesDate(track.IndexedAtUtc, node.Operator, node.Value, utcNow),
            "likedAtUtc" => MatchesDate(track.LikedAtUtc, node.Operator, node.Value, utcNow),
            "lastPlayedAtUtc" => MatchesDate(track.LastPlayedAtUtc, node.Operator, node.Value, utcNow),
            _ => false,
        };
    }

    private static bool MatchesGenre(string? rawGenre, string op, JsonElement? value)
    {
        if (op is "isEmpty") return string.IsNullOrWhiteSpace(rawGenre);
        if (op is "isNotEmpty") return !string.IsNullOrWhiteSpace(rawGenre);

        var target = value?.GetString();
        if (string.IsNullOrEmpty(target)) return false;

        if (op is "equals" or "notEquals")
        {
            if (string.IsNullOrWhiteSpace(rawGenre))
                return op == "notEquals";

            var anyExact = false;
            foreach (var part in rawGenre.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, target, StringComparison.OrdinalIgnoreCase))
                {
                    anyExact = true;
                    break;
                }
            }
            return op == "equals" ? anyExact : !anyExact;
        }

        return MatchesString(rawGenre, op, value);
    }

    private static bool MatchesString(string? fieldValue, string op, JsonElement? value)
    {
        if (op is "isEmpty") return string.IsNullOrWhiteSpace(fieldValue);
        if (op is "isNotEmpty") return !string.IsNullOrWhiteSpace(fieldValue);

        var target = value?.GetString();
        if (string.IsNullOrEmpty(target)) return false;

        var actual = fieldValue?.Trim() ?? string.Empty;
        return op switch
        {
            "equals" => string.Equals(actual, target, StringComparison.OrdinalIgnoreCase),
            "notEquals" => !string.Equals(actual, target, StringComparison.OrdinalIgnoreCase),
            "contains" => actual.Contains(target, StringComparison.OrdinalIgnoreCase),
            "notContains" => !actual.Contains(target, StringComparison.OrdinalIgnoreCase),
            "startsWith" => actual.StartsWith(target, StringComparison.OrdinalIgnoreCase),
            "endsWith" => actual.EndsWith(target, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static bool MatchesNullableInt(int? fieldValue, string op, JsonElement? value)
    {
        if (op is "isEmpty") return fieldValue is null;
        if (op is "isNotEmpty") return fieldValue is not null;

        if (fieldValue is not { } actual || value is not { } v || !v.TryGetInt32(out var target))
            return false;

        return op switch
        {
            "eq" => actual == target,
            "neq" => actual != target,
            "gt" => actual > target,
            "gte" => actual >= target,
            "lt" => actual < target,
            "lte" => actual <= target,
            _ => false,
        };
    }

    private static bool MatchesDate(DateTime? fieldValue, string op, JsonElement? value, DateTime utcNow)
    {
        if (op is "isEmpty") return fieldValue is null;
        if (op is "isNotEmpty") return fieldValue is not null;

        if (op is "inLastDays" or "notInLastDays")
        {
            if (value is not { } v || !v.TryGetInt32(out var days))
                return false;
            var cutoff = utcNow.AddDays(-days);
            var isWithin = fieldValue is { } dt && dt >= cutoff;
            return op == "inLastDays" ? isWithin : !isWithin;
        }

        if (fieldValue is not { } actual || value is not { } raw || raw.ValueKind != JsonValueKind.String)
            return false;

        var rawStr = raw.GetString();
        if (string.IsNullOrEmpty(rawStr) || !SmartPlaylistValidator.TryParseUtcDate(rawStr, out var target))
            return false;

        return op switch
        {
            "before" => actual < target,
            "after" => actual > target,
            _ => false,
        };
    }

    private static IEnumerable<SmartTrackRow> ApplySort(
        List<SmartTrackRow> rows,
        string? sortBy,
        string? sortDirection)
    {
        var desc = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);

        IOrderedEnumerable<SmartTrackRow> ordered = sortBy switch
        {
            "title" => desc
                ? rows.OrderByDescending(r => r.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(r => r.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            "artist" => desc
                ? rows.OrderByDescending(r => r.Artist ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(r => r.Artist ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            "album" => desc
                ? rows.OrderByDescending(r => r.Album ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(r => r.Album ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            "genre" => desc
                ? rows.OrderByDescending(r => r.Genre ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(r => r.Genre ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            "year" => desc
                ? rows.OrderByDescending(r => r.Year.HasValue).ThenByDescending(r => r.Year ?? int.MinValue)
                : rows.OrderByDescending(r => r.Year.HasValue).ThenBy(r => r.Year ?? int.MaxValue),
            "durationSeconds" => desc
                ? rows.OrderByDescending(r => r.DurationSeconds.HasValue).ThenByDescending(r => r.DurationSeconds ?? int.MinValue)
                : rows.OrderByDescending(r => r.DurationSeconds.HasValue).ThenBy(r => r.DurationSeconds ?? int.MaxValue),
            "playCount" => desc
                ? rows.OrderByDescending(r => r.PlayCount)
                : rows.OrderBy(r => r.PlayCount),
            "indexedAtUtc" => desc
                ? rows.OrderByDescending(r => r.IndexedAtUtc)
                : rows.OrderBy(r => r.IndexedAtUtc),
            "likedAtUtc" => desc
                ? rows.OrderByDescending(r => r.LikedAtUtc.HasValue).ThenByDescending(r => r.LikedAtUtc ?? DateTime.MinValue)
                : rows.OrderByDescending(r => r.LikedAtUtc.HasValue).ThenBy(r => r.LikedAtUtc ?? DateTime.MaxValue),
            "lastPlayedAtUtc" => desc
                ? rows.OrderByDescending(r => r.LastPlayedAtUtc.HasValue).ThenByDescending(r => r.LastPlayedAtUtc ?? DateTime.MinValue)
                : rows.OrderByDescending(r => r.LastPlayedAtUtc.HasValue).ThenBy(r => r.LastPlayedAtUtc ?? DateTime.MaxValue),
            // Default: acquiredAtUtc
            _ => desc
                ? rows.OrderByDescending(r => r.AcquiredAtUtc.HasValue).ThenByDescending(r => r.AcquiredAtUtc ?? DateTime.MinValue)
                : rows.OrderByDescending(r => r.AcquiredAtUtc.HasValue).ThenBy(r => r.AcquiredAtUtc ?? DateTime.MaxValue),
        };

        return ordered.ThenBy(r => r.Id);
    }

    private sealed record ProjectedGrantedSong(
        int Id,
        string? Title,
        string? Artist,
        string? Album,
        string? Genre,
        int? Year,
        int? DurationSeconds,
        DateTime? AcquiredAtUtc,
        DateTime IndexedAtUtc);
}
