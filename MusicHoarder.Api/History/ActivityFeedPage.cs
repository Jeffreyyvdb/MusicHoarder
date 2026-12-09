using MusicHoarder.Api.Endpoints;

namespace MusicHoarder.Api.History;

/// <summary>
/// The in-memory half of <c>GET /api/history</c>: once every source has collected its entries for the
/// window, this narrows them by artist, album, problems and category, counts the chips, orders the
/// result and cuts one page at the cursor. It reads no database, so its rules test without one.
/// </summary>
internal static class ActivityFeedPage
{
    internal static HistoryFeedResponse Build(
        IEnumerable<IReadOnlyList<HistorySummary>> perSource,
        string? artist,
        string? album,
        bool? problems,
        HashSet<string>? wanted,
        DateTime? cursorAt,
        string cursorId,
        int pageSize)
    {
        var all = new List<HistorySummary>();
        foreach (var batch in perSource)
        {
            all.AddRange(batch);
        }

        if (!string.IsNullOrWhiteSpace(artist))
        {
            all = all.Where(s => string.Equals(s.AlbumArtist, artist, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (!string.IsNullOrWhiteSpace(album))
        {
            all = all.Where(s => string.Equals(s.Album, album, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // "Only problems" narrows before the counts, so with it on the chips answer "where did things
        // go wrong" rather than "how much happened". An empty result then means something specific:
        // nothing went wrong, as opposed to nothing happened.
        if (problems == true)
        {
            all = all.Where(s => s.Tint is ActivityTint.Warn or ActivityTint.Error).ToList();
        }

        // Counts are taken before the category filter so the chips always show what selecting them
        // would reveal, not what the current selection happens to contain.
        var counts = all
            .GroupBy(s => s.Category)
            .ToDictionary(g => g.Key, g => g.Count());

        if (wanted is not null)
        {
            all = all.Where(s => wanted.Contains(s.Category)).ToList();
        }

        var ordered = all
            .OrderByDescending(s => s.LatestWrittenAtUtc)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();

        // The cursor carries the last entry's (timestamp, id) so a sweep that stamped a thousand rows
        // in the same millisecond pages cleanly instead of losing the tail of that millisecond.
        if (cursorAt is { } at)
        {
            ordered = ordered
                .Where(s => s.LatestWrittenAtUtc < at
                    || (s.LatestWrittenAtUtc == at && string.CompareOrdinal(s.Id, cursorId) > 0))
                .ToList();
        }

        var page = ordered.Take(pageSize).ToList();
        var hasMore = ordered.Count > pageSize;
        var last = page.Count > 0 ? page[^1] : null;
        var nextCursor = hasMore && last is not null
            ? $"{last.LatestWrittenAtUtc:O}|{last.Id}"
            : null;

        return new HistoryFeedResponse(page, nextCursor, all.Count, counts);
    }

    /// <summary>Parses the repeatable/comma-separated <c>category</c> filter. Null means "everything".</summary>
    internal static HashSet<string>? ParseCategories(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant())
            .Where(c => ActivityCategory.All.Contains(c))
            .ToHashSet();
        return set.Count > 0 ? set : null;
    }

    internal static (DateTime? At, string Id) ParseCursor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, "");
        var pipe = raw.IndexOf('|');
        var timePart = pipe < 0 ? raw : raw[..pipe];
        var idPart = pipe < 0 ? "" : raw[(pipe + 1)..];
        return DateTime.TryParse(
            timePart, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? (parsed, idPart)
            : (null, "");
    }
}
