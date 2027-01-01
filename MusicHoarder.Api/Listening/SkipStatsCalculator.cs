namespace MusicHoarder.Api.Listening;

public static class SkipStatsCalculator
{
    public const int TopTracksLimit = 10;
    public const int TopArtistsLimit = 10;

    internal static SkipStats ComputeFromRollups(
        int totalSkips,
        IReadOnlyList<TopSkippedSongRollup> topSongs,
        IReadOnlyList<SkipPositionRow> topSongPositions,
        IReadOnlyDictionary<int, TrackMetadataSnapshot> topSongMetadata,
        IReadOnlyList<SkipArtistRollup> artistRollups,
        IReadOnlyDictionary<int, int> playsBySong,
        IReadOnlyDictionary<string, int> playsByArtist,
        ArtistCreditCache artistCache)
    {
        var positionsBySong = new Dictionary<int, List<double>>();
        foreach (var row in topSongPositions)
        {
            if (!positionsBySong.TryGetValue(row.SongId, out var list))
            {
                list = [];
                positionsBySong[row.SongId] = list;
            }

            list.Add(row.PositionSeconds);
        }

        var topTracks = topSongs
            .Select(s =>
            {
                var meta = topSongMetadata.TryGetValue(s.SongId, out var snapshot)
                    ? snapshot
                    : new TrackMetadataSnapshot(s.SongId, string.Empty, null, null);
                double? median = positionsBySong.TryGetValue(s.SongId, out var positions)
                    ? Median(positions)
                    : null;
                return new SkipTrack(
                    s.SongId,
                    meta.Title,
                    meta.Artist,
                    meta.Album,
                    s.Skips,
                    playsBySong.GetValueOrDefault(s.SongId),
                    median);
            })
            .ToList();

        var artists = new Dictionary<string, SkipArtistAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var rollup in artistRollups)
        {
            foreach (var artist in artistCache.GetArtists(rollup.Artist))
            {
                if (!artists.TryGetValue(artist, out var acc))
                {
                    acc = new SkipArtistAccumulator(artist);
                    artists[artist] = acc;
                }

                acc.Add(artist, rollup.Skips, rollup.LatestSkippedAtUtc);
            }
        }

        var topArtists = artists.Values
            .OrderByDescending(a => a.Skips)
            .ThenByDescending(a => a.Latest)
            .ThenBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
            .Take(TopArtistsLimit)
            .Select(a => new SkipArtist(
                ListeningStatsCalculator.MostCommonWeighted(a.Spellings),
                a.Skips,
                playsByArtist.GetValueOrDefault(a.Key)))
            .ToList();

        return new SkipStats(totalSkips, topTracks, topArtists);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private sealed class SkipArtistAccumulator(string key)
    {
        public string Key { get; } = key;
        public int Skips { get; private set; }
        public DateTime Latest { get; private set; } = DateTime.MinValue;
        public Dictionary<string, int> Spellings { get; } = new(StringComparer.Ordinal);

        public void Add(string spelling, int skips, DateTime latest)
        {
            Skips += skips;
            if (latest > Latest)
                Latest = latest;
            Spellings[spelling] = Spellings.GetValueOrDefault(spelling) + skips;
        }
    }
}
