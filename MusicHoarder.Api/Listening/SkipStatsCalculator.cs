namespace MusicHoarder.Api.Listening;

/// <summary>
/// The skips block of the listening stats, as a pure function over the range's skips and plays.
/// Artists are attributed the way <see cref="ListeningStatsCalculator"/> attributes plays, so a
/// skip rate (skips over plays) compares like with like.
/// </summary>
public static class SkipStatsCalculator
{
    public const int TopTracksLimit = 10;
    public const int TopArtistsLimit = 10;

    public static SkipStats Compute(IReadOnlyList<SkipRow> skips, IReadOnlyList<ListeningEventRow> plays)
    {
        if (skips.Count == 0)
            return SkipStats.None;

        var playsBySong = plays.GroupBy(p => p.SongId).ToDictionary(g => g.Key, g => g.Count());
        var playsByArtist = plays
            .SelectMany(p => ListeningStatsCalculator.ArtistsOf(p.Artist))
            .GroupBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var topTracks = skips
            .GroupBy(s => s.SongId)
            .Select(g => (Group: g, Latest: g.MaxBy(s => s.SkippedAtUtc)!))
            .OrderByDescending(x => x.Group.Count())
            .ThenByDescending(x => x.Latest.SkippedAtUtc)
            .ThenBy(x => x.Group.Key)
            .Take(TopTracksLimit)
            .Select(x => new SkipTrack(
                x.Group.Key, x.Latest.Title, x.Latest.Artist, x.Latest.Album,
                x.Group.Count(),
                playsBySong.GetValueOrDefault(x.Group.Key),
                Median(x.Group.Where(s => s.PositionSeconds is not null).Select(s => s.PositionSeconds!.Value))))
            .ToList();

        var topArtists = skips
            .SelectMany(s => ListeningStatsCalculator.ArtistsOf(s.Artist).Select(a => (Artist: a, Skip: s)))
            .GroupBy(x => x.Artist, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Group: g, Latest: g.Max(x => x.Skip.SkippedAtUtc)))
            .OrderByDescending(x => x.Group.Count())
            .ThenByDescending(x => x.Latest)
            .ThenBy(x => x.Group.Key, StringComparer.OrdinalIgnoreCase)
            .Take(TopArtistsLimit)
            .Select(x => new SkipArtist(
                ListeningStatsCalculator.MostCommon(x.Group.Select(g => g.Artist)),
                x.Group.Count(),
                playsByArtist.GetValueOrDefault(x.Group.Key)))
            .ToList();

        return new SkipStats(skips.Count, topTracks, topArtists);
    }

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return null;
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
