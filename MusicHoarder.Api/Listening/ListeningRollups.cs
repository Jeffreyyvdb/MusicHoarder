using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Listening;

/// <summary>
/// SQL-aggregated play rollup grouped by <c>(SongId, Artist, AlbumArtist, Album, Genre)</c>.
/// </summary>
public sealed record PlayMetadataRollup(
    int SongId,
    string? Artist,
    string? AlbumArtist,
    string? Album,
    string? Genre,
    int Streams,
    long Seconds,
    DateTime LatestPlayedAtUtc);

/// <summary>
/// SQL-aggregated play rollup grouped by caller-local calendar date and local hour (0..23).
/// </summary>
public sealed record LocalHourBucket(
    DateTime LocalDate,
    int LocalHour,
    int Streams,
    long Seconds);

/// <summary>
/// Single winning <c>(SongId, LocalDate)</c> candidate with at least 2 plays in a local day.
/// </summary>
public sealed record RepeatedDayRollup(
    int SongId,
    DateTime LocalDate,
    int Streams,
    DateTime LatestPlayedAtUtc);

/// <summary>
/// Track display metadata fetched only for the bounded top-N tracks or repeated-day winner.
/// </summary>
public sealed record TrackMetadataSnapshot(
    int SongId,
    string Title,
    string? Artist,
    string? Album);

/// <summary>
/// SQL-aggregated top skipped song row ordered by skip count, latest skip timestamp, and song ID.
/// </summary>
public sealed record TopSkippedSongRollup(
    int SongId,
    int Skips,
    DateTime LatestSkippedAtUtc);

/// <summary>
/// Non-null skip position row fetched only for the top skipped songs to compute exact medians.
/// </summary>
public sealed record SkipPositionRow(
    int SongId,
    double PositionSeconds);

/// <summary>
/// SQL-aggregated skip rollup grouped by raw <c>Artist</c> credit string.
/// </summary>
public sealed record SkipArtistRollup(
    string Artist,
    int Skips,
    DateTime LatestSkippedAtUtc);

/// <summary>
/// Per-request memoization cache for <see cref="ArtistCreditNormalizer.SplitArtists"/> keyed by
/// raw <c>Artist</c> credit string, shared across <c>Totals</c>, <c>TopArtists</c>, and
/// <see cref="SkipStatsCalculator"/>.
/// </summary>
public sealed class ArtistCreditCache
{
    private readonly Dictionary<string, string[]> _cache = new(StringComparer.Ordinal);

    public string[] GetArtists(string? credit)
    {
        if (string.IsNullOrWhiteSpace(credit))
            return [];

        if (_cache.TryGetValue(credit, out var cached))
            return cached;

        var parsed = ArtistCreditNormalizer.SplitArtists(credit)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .DistinctBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _cache[credit] = parsed;
        return parsed;
    }
}

/// <summary>
/// Per-request memoization cache for <see cref="MultiValue.Split"/> keyed by raw <c>Genre</c> string.
/// </summary>
internal sealed class GenreSplitCache
{
    private readonly Dictionary<string, string[]> _cache = new(StringComparer.Ordinal);

    public string[] GetGenres(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre))
            return [];

        if (_cache.TryGetValue(genre, out var cached))
            return cached;

        var parsed = MultiValue.Split(genre)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _cache[genre] = parsed;
        return parsed;
    }
}
