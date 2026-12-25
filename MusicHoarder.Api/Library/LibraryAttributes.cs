namespace MusicHoarder.Api.Library;

/// <summary>
/// Shared normalization and matching rules for library browse attributes (multi-value genres,
/// release decades, and lossless/lossy audio formats). Both the index endpoints
/// (<c>GET /api/genres</c>, <c>GET /api/decades</c>) and <c>GET /api/albums</c> read these helpers
/// so index counts always match filtered album and track counts.
/// </summary>
public static class LibraryAttributes
{
    public const string UnknownKey = "unknown";
    public const string UnknownLabel = "Unknown";

    private static readonly HashSet<string> LosslessExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac",
        ".alac",
        ".wav",
        ".aiff",
        ".aif",
        ".ape",
        ".wv",
    };

    /// <summary>
    /// Splits a ';'-joined genre tag into distinct, trimmed, case-folded genres, preserving the
    /// first-seen display casing for each genre.
    /// </summary>
    public static IReadOnlyList<string> SplitGenres(string? rawGenre)
    {
        if (string.IsNullOrWhiteSpace(rawGenre))
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var segment in rawGenre.Split(';'))
        {
            var trimmed = segment.Trim();
            if (trimmed.Length == 0)
                continue;

            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        return result;
    }

    /// <summary>
    /// Returns true when <paramref name="rawGenre"/> contains <paramref name="targetGenre"/>
    /// (case-insensitive) after splitting multi-value ';'-joined tags.
    /// </summary>
    public static bool HasGenre(string? rawGenre, string? targetGenre)
    {
        if (string.IsNullOrWhiteSpace(rawGenre) || string.IsNullOrWhiteSpace(targetGenre))
            return false;

        var target = targetGenre.Trim();
        foreach (var genre in SplitGenres(rawGenre))
        {
            if (string.Equals(genre, target, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Maps a track year to its release decade bucket (e.g. 1994 -&gt; ("1990s", "1990s", 1990)),
    /// or the Unknown bucket when the year is missing or non-positive.
    /// </summary>
    public static (string Key, string Label, int? StartYear) DecadeBucketFor(int? year)
    {
        if (year is null or <= 0)
            return (UnknownKey, UnknownLabel, null);

        var startYear = (year.Value / 10) * 10;
        var label = $"{startYear}s";
        return (label, label, startYear);
    }

    /// <summary>
    /// Parses a decade query parameter ("1990s", "1990", or "unknown").
    /// </summary>
    public static bool TryParseDecade(string? raw, out int? startYear, out bool isUnknown)
    {
        startYear = null;
        isUnknown = false;

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Equals(UnknownKey, StringComparison.OrdinalIgnoreCase))
        {
            isUnknown = true;
            return true;
        }

        var numeric = trimmed.EndsWith('s') || trimmed.EndsWith('S')
            ? trimmed[..^1]
            : trimmed;

        if (int.TryParse(numeric, out var parsed) && parsed > 0)
        {
            startYear = (parsed / 10) * 10;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="year"/> falls in the decade requested by
    /// <paramref name="decadeParam"/>.
    /// </summary>
    public static bool MatchesDecade(int? year, string? decadeParam)
    {
        if (!TryParseDecade(decadeParam, out var startYear, out var isUnknown))
            return false;

        if (isUnknown)
            return year is null or <= 0;

        return year is > 0 && (year.Value / 10) * 10 == startYear;
    }

    /// <summary>
    /// Returns true when <paramref name="extension"/> is a lossless audio format
    /// (FLAC, ALAC, WAV, AIFF/AIF, APE, WV), with or without a leading dot.
    /// </summary>
    public static bool IsLossless(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return false;

        var trimmed = extension.Trim();
        var normalized = trimmed.StartsWith('.') ? trimmed : $".{trimmed}";
        return LosslessExtensions.Contains(normalized);
    }

    /// <summary>
    /// Returns true when <paramref name="extension"/> is a non-empty lossy audio format.
    /// </summary>
    public static bool IsLossy(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && !IsLossless(extension);

    /// <summary>
    /// Matches <paramref name="extension"/> against <paramref name="formatParam"/>
    /// ("lossless" or "lossy", case-insensitive). Unrecognized values match nothing.
    /// </summary>
    public static bool MatchesFormat(string? extension, string? formatParam)
    {
        if (string.IsNullOrWhiteSpace(formatParam))
            return true;

        var normalized = formatParam.Trim();
        if (normalized.Equals("lossless", StringComparison.OrdinalIgnoreCase))
            return IsLossless(extension);
        if (normalized.Equals("lossy", StringComparison.OrdinalIgnoreCase))
            return IsLossy(extension);

        return false;
    }
}
