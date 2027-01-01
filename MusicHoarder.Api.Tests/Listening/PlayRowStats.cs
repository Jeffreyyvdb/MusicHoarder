using MusicHoarder.Api.Listening;

namespace MusicHoarder.Api.Tests.Listening;

/// <summary>Groups plain play and skip rows the way the database does, then runs the calculators over the groups.</summary>
internal static class PlayRowStats
{
    public static ListeningStats Compute(
        IReadOnlyList<ListeningEventRow> events,
        IReadOnlyList<ListeningEventRow> recent,
        ListeningRange range,
        DateTime nowUtc,
        TimeSpan utcOffset,
        DateTime? firstPlayAtUtc)
    {
        var recentStreams = recent
            .OrderByDescending(e => e.PlayedAtUtc)
            .Take(ListeningStatsCalculator.RecentLimit)
            .Select(e => new RecentStream(e.SongId, e.Title, e.Artist, e.Album, e.PlayedAtUtc))
            .ToList();

        if (events.Count == 0)
        {
            return ListeningStatsCalculator.Empty(range, nowUtc, firstPlayAtUtc, recentStreams);
        }

        var playRollups = events
            .GroupBy(e => (e.SongId, e.Artist, e.AlbumArtist, e.Album, e.Genre))
            .Select(g => new PlayMetadataRollup(
                g.Key.SongId,
                g.Key.Artist,
                g.Key.AlbumArtist,
                g.Key.Album,
                g.Key.Genre,
                g.Count(),
                g.Sum(e => (long)(e.DurationSeconds ?? 0)),
                g.Max(e => e.PlayedAtUtc)))
            .ToList();

        var localHourBuckets = events
            .Select(e => (Row: e, Local: e.PlayedAtUtc + utcOffset))
            .GroupBy(x => (x.Local.Date, x.Local.Hour))
            .Select(g => new LocalHourBucket(
                g.Key.Date,
                g.Key.Hour,
                g.Count(),
                g.Sum(x => (long)(x.Row.DurationSeconds ?? 0))))
            .ToList();

        var repeated = events
            .Select(e => (Row: e, LocalDate: (e.PlayedAtUtc + utcOffset).Date))
            .GroupBy(x => (x.Row.SongId, x.LocalDate))
            .Select(g => (
                g.Key.SongId,
                g.Key.LocalDate,
                Streams: g.Count(),
                Latest: g.MaxBy(x => x.Row.PlayedAtUtc).Row))
            .Where(x => x.Streams >= 2)
            .OrderByDescending(x => x.Streams)
            .ThenByDescending(x => x.LocalDate)
            .FirstOrDefault();

        var repeatedRollup = repeated.Streams >= 2
            ? new RepeatedDayRollup(repeated.SongId, repeated.LocalDate, repeated.Streams, repeated.Latest.PlayedAtUtc)
            : null;
        var repeatedMeta = repeated.Streams >= 2
            ? new TrackMetadataSnapshot(repeated.SongId, repeated.Latest.Title, repeated.Latest.Artist, repeated.Latest.Album)
            : null;

        var topTrackIds = ListeningStatsCalculator.SelectTopTrackKeys(playRollups).Select(x => x.SongId).ToHashSet();
        var topTrackMeta = events
            .Where(e => topTrackIds.Contains(e.SongId))
            .GroupBy(e => e.SongId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var latest = g.MaxBy(e => e.PlayedAtUtc)!;
                    return new TrackMetadataSnapshot(g.Key, latest.Title, latest.Artist, latest.Album);
                });

        var result = ListeningStatsCalculator.ComputeFromRollups(
            playRollups,
            localHourBuckets,
            repeatedRollup,
            topTrackMeta,
            repeatedMeta,
            recentStreams,
            range,
            nowUtc,
            utcOffset,
            firstPlayAtUtc,
            new ArtistCreditCache());

        return result.Stats;
    }

    public static SkipStats Compute(IReadOnlyList<SkipRow> skips, IReadOnlyList<ListeningEventRow> plays)
    {
        if (skips.Count == 0)
            return SkipStats.None;

        var artistCache = new ArtistCreditCache();
        var playsBySong = new Dictionary<int, int>();
        var playsByArtist = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in plays)
        {
            playsBySong[p.SongId] = playsBySong.GetValueOrDefault(p.SongId) + 1;
            foreach (var artist in artistCache.GetArtists(p.Artist))
                playsByArtist[artist] = playsByArtist.GetValueOrDefault(artist) + 1;
        }

        var topSongGroups = skips
            .GroupBy(s => s.SongId)
            .Select(g => (Group: g, Latest: g.MaxBy(s => s.SkippedAtUtc)!))
            .OrderByDescending(x => x.Group.Count())
            .ThenByDescending(x => x.Latest.SkippedAtUtc)
            .ThenBy(x => x.Group.Key)
            .Take(SkipStatsCalculator.TopTracksLimit)
            .ToList();

        var topSongs = topSongGroups
            .Select(x => new TopSkippedSongRollup(x.Group.Key, x.Group.Count(), x.Latest.SkippedAtUtc))
            .ToList();

        var topSongPositions = topSongGroups
            .SelectMany(x => x.Group
                .Where(s => s.PositionSeconds is not null)
                .Select(s => new SkipPositionRow(x.Group.Key, s.PositionSeconds!.Value)))
            .ToList();

        var topSongMeta = topSongGroups.ToDictionary(
            x => x.Group.Key,
            x => new TrackMetadataSnapshot(x.Group.Key, x.Latest.Title, x.Latest.Artist, x.Latest.Album));

        var artistRollups = skips
            .Where(s => s.Artist is not null)
            .GroupBy(s => s.Artist!, StringComparer.Ordinal)
            .Select(g => new SkipArtistRollup(g.Key, g.Count(), g.Max(s => s.SkippedAtUtc)))
            .ToList();

        return SkipStatsCalculator.ComputeFromRollups(
            skips.Count,
            topSongs,
            topSongPositions,
            topSongMeta,
            artistRollups,
            playsBySong,
            playsByArtist,
            artistCache);
    }
}
