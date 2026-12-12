using System.Globalization;
using MusicHoarder.Api.Metadata;

namespace MusicHoarder.Api.Listening;

/// <summary>
/// Every aggregate the listening page shows, as one pure function over a caller's own play rows, so
/// none of it needs a database to be tested. The caps below are the page's: it never gets more than
/// that many of a list, whatever the library holds.
/// </summary>
public static class ListeningStatsCalculator
{
    public const int TopTracksLimit = 10;
    public const int TopArtistsLimit = 10;
    public const int TopAlbumsLimit = 10;
    public const int TopGenresLimit = 12;
    public const int RecentLimit = 50;
    public const int NightEndsBeforeHour = 5;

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
            .Take(RecentLimit)
            .Select(e => new RecentStream(e.SongId, e.Title, e.Artist, e.Album, e.PlayedAtUtc))
            .ToList();

        if (events.Count == 0)
        {
            return Empty(range, nowUtc, firstPlayAtUtc, recentStreams);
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

        var topTrackIds = SelectTopTrackKeys(playRollups).Select(x => x.SongId).ToHashSet();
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

        var result = ComputeFromRollups(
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

    internal sealed record RollupComputationResult(
        ListeningStats Stats,
        IReadOnlyDictionary<int, int> PlaysBySong,
        IReadOnlyDictionary<string, int> PlaysByArtist);

    internal static ListeningStats Empty(
        ListeningRange range,
        DateTime nowUtc,
        DateTime? firstPlayAtUtc,
        IReadOnlyList<RecentStream> recent) =>
        new(
            range.Key(),
            range.FromUtc(nowUtc),
            firstPlayAtUtc,
            new ListeningTotals(0, 0, 0, 0, 0),
            [],
            [],
            [],
            [],
            new int[24],
            new int[7],
            [],
            new ListeningFacts(null, 0, null, null, null, null),
            recent,
            SkipStats.None);

    internal static List<(int SongId, DateTime LatestPlayedAtUtc)> SelectTopTrackKeys(
        IReadOnlyList<PlayMetadataRollup> playRollups)
    {
        if (playRollups.Count == 0)
            return [];

        var bySong = new Dictionary<int, SongAccumulator>();
        foreach (var r in playRollups)
        {
            if (bySong.TryGetValue(r.SongId, out var acc))
            {
                acc.Streams += r.Streams;
                acc.Seconds += r.Seconds;
                if (r.LatestPlayedAtUtc > acc.Latest)
                    acc.Latest = r.LatestPlayedAtUtc;
            }
            else
            {
                bySong[r.SongId] = new SongAccumulator(r.Streams, r.Seconds, r.LatestPlayedAtUtc);
            }
        }

        return bySong
            .Select(kv => new Ranked<int>(kv.Key, kv.Value.Streams, kv.Value.Seconds, kv.Value.Latest))
            .OrderByRank()
            .Take(TopTracksLimit)
            .Select(r => (r.Item, r.Latest))
            .ToList();
    }

    internal static RollupComputationResult ComputeFromRollups(
        IReadOnlyList<PlayMetadataRollup> playRollups,
        IReadOnlyList<LocalHourBucket> localHourBuckets,
        RepeatedDayRollup? mostRepeated,
        IReadOnlyDictionary<int, TrackMetadataSnapshot> topTrackMetadata,
        TrackMetadataSnapshot? mostRepeatedMetadata,
        IReadOnlyList<RecentStream> recent,
        ListeningRange range,
        DateTime nowUtc,
        TimeSpan utcOffset,
        DateTime? firstPlayAtUtc,
        ArtistCreditCache artistCache)
    {
        if (playRollups.Count == 0)
        {
            return new RollupComputationResult(
                Empty(range, nowUtc, firstPlayAtUtc, recent),
                new Dictionary<int, int>(),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
        }

        var genreCache = new GenreSplitCache();
        var totalStreams = 0;
        long totalSeconds = 0;

        var songs = new Dictionary<int, SongAccumulator>();
        var artists = new Dictionary<string, ArtistAccumulator>(StringComparer.OrdinalIgnoreCase);
        var albums = new Dictionary<(string Artist, string Album), AlbumAccumulator>(PairComparer.Instance);
        var genres = new Dictionary<string, GenreAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in playRollups)
        {
            totalStreams += r.Streams;
            totalSeconds += r.Seconds;

            if (songs.TryGetValue(r.SongId, out var songAcc))
            {
                songAcc.Streams += r.Streams;
                songAcc.Seconds += r.Seconds;
                if (r.LatestPlayedAtUtc > songAcc.Latest)
                    songAcc.Latest = r.LatestPlayedAtUtc;
            }
            else
            {
                songs[r.SongId] = new SongAccumulator(r.Streams, r.Seconds, r.LatestPlayedAtUtc);
            }

            foreach (var artist in artistCache.GetArtists(r.Artist))
            {
                if (!artists.TryGetValue(artist, out var artistAcc))
                {
                    artistAcc = new ArtistAccumulator();
                    artists[artist] = artistAcc;
                }

                artistAcc.Add(artist, r.SongId, r.Streams, r.Seconds, r.LatestPlayedAtUtc);
            }

            if (AlbumKeyOf(r.Artist, r.AlbumArtist, r.Album) is { } albumKey)
            {
                if (!albums.TryGetValue(albumKey, out var albumAcc))
                {
                    albumAcc = new AlbumAccumulator();
                    albums[albumKey] = albumAcc;
                }

                albumAcc.Add(albumKey.Artist, albumKey.Album, r.SongId, r.Streams, r.Seconds, r.LatestPlayedAtUtc);
            }

            foreach (var genre in genreCache.GetGenres(r.Genre))
            {
                if (!genres.TryGetValue(genre, out var genreAcc))
                {
                    genreAcc = new GenreAccumulator();
                    genres[genre] = genreAcc;
                }

                genreAcc.Add(genre, r.Streams);
            }
        }

        var totals = new ListeningTotals(
            totalStreams,
            Minutes(totalSeconds),
            songs.Count,
            artists.Count,
            albums.Count);

        var topTracks = songs
            .Select(kv => new Ranked<int>(kv.Key, kv.Value.Streams, kv.Value.Seconds, kv.Value.Latest))
            .OrderByRank()
            .Take(TopTracksLimit)
            .Select(r =>
            {
                var meta = topTrackMetadata.TryGetValue(r.Item, out var snapshot)
                    ? snapshot
                    : new TrackMetadataSnapshot(r.Item, string.Empty, null, null);
                return new TopTrack(r.Item, meta.Title, meta.Artist, meta.Album, r.Streams, Minutes(r.Seconds));
            })
            .ToList();

        var topArtists = artists
            .Select(kv => new Ranked<ArtistAccumulator>(kv.Value, kv.Value.Streams, kv.Value.Seconds, kv.Value.Latest))
            .OrderByRank()
            .Take(TopArtistsLimit)
            .Select(r => new TopArtist(
                MostCommonWeighted(r.Item.Spellings),
                r.Streams,
                Minutes(r.Seconds),
                RepresentativeSong(r.Item.Songs)))
            .ToList();

        var topAlbums = albums
            .Select(kv => new Ranked<AlbumAccumulator>(kv.Value, kv.Value.Streams, kv.Value.Seconds, kv.Value.Latest))
            .OrderByRank()
            .Take(TopAlbumsLimit)
            .Select(r => new TopAlbum(
                MostCommonWeighted(r.Item.AlbumSpellings),
                NullIfEmpty(MostCommonWeighted(r.Item.ArtistSpellings)),
                r.Streams,
                Minutes(r.Seconds),
                RepresentativeSong(r.Item.Songs)))
            .ToList();

        var topGenres = genres
            .Select(kv => (Name: MostCommonWeighted(kv.Value.Spellings), kv.Value.Streams))
            .OrderByDescending(g => g.Streams)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(TopGenresLimit)
            .Select(g => new TopGenre(g.Name, g.Streams))
            .ToList();

        var (clock, weekdays, days, facts) = ComputeTimeBuckets(
            localHourBuckets,
            mostRepeated,
            mostRepeatedMetadata,
            nowUtc + utcOffset);

        var playsBySong = new Dictionary<int, int>(songs.Count);
        foreach (var (songId, acc) in songs)
            playsBySong[songId] = acc.Streams;

        var playsByArtist = new Dictionary<string, int>(artists.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (artist, acc) in artists)
            playsByArtist[artist] = acc.Streams;

        var stats = new ListeningStats(
            range.Key(),
            range.FromUtc(nowUtc),
            firstPlayAtUtc,
            totals,
            topTracks,
            topArtists,
            topAlbums,
            topGenres,
            clock,
            weekdays,
            days,
            facts,
            recent,
            SkipStats.None);

        return new RollupComputationResult(stats, playsBySong, playsByArtist);
    }

    private static (int[] Clock, int[] Weekdays, List<ListeningDay> Days, ListeningFacts Facts) ComputeTimeBuckets(
        IReadOnlyList<LocalHourBucket> buckets,
        RepeatedDayRollup? mostRepeated,
        TrackMetadataSnapshot? mostRepeatedMetadata,
        DateTime localNow)
    {
        var clock = new int[24];
        var weekdays = new int[7];

        if (buckets.Count == 0)
            return (clock, weekdays, [], new ListeningFacts(null, 0, null, null, null, null));

        var ordered = buckets as LocalHourBucket[] ?? buckets.ToArray();
        Array.Sort(ordered, static (a, b) =>
        {
            var cmp = a.LocalDate.CompareTo(b.LocalDate);
            return cmp != 0 ? cmp : a.LocalHour.CompareTo(b.LocalHour);
        });

        var days = new List<ListeningDay>();
        var activeDates = new List<DateTime>();

        var totalStreams = 0;
        DateTime? currentDate = null;
        var currentDayStreams = 0;
        long currentDaySeconds = 0;

        DateTime? busiestDate = null;
        var busiestStreams = -1;

        LongestStreak? longestStreak = null;
        DateTime streakStart = default;
        DateTime? previousDate = null;
        var streakLength = 0;

        void FlushDay(DateTime date, int dayStreams, long daySeconds)
        {
            days.Add(new ListeningDay(DayKey(date), dayStreams, Minutes(daySeconds)));
            activeDates.Add(date);

            if (dayStreams >= busiestStreams)
            {
                busiestStreams = dayStreams;
                busiestDate = date;
            }

            if (previousDate is { } prev && date == prev.AddDays(1))
            {
                streakLength++;
            }
            else
            {
                streakStart = date;
                streakLength = 1;
            }

            previousDate = date;
            if (longestStreak is null || streakLength >= longestStreak.Days)
                longestStreak = new LongestStreak(streakLength, DayKey(streakStart), DayKey(date));
        }

        foreach (var bucket in ordered)
        {
            var date = bucket.LocalDate.Date;
            totalStreams += bucket.Streams;
            clock[bucket.LocalHour] += bucket.Streams;
            weekdays[((int)date.DayOfWeek + 6) % 7] += bucket.Streams;

            if (currentDate is { } cur && cur != date)
            {
                FlushDay(cur, currentDayStreams, currentDaySeconds);
                currentDayStreams = 0;
                currentDaySeconds = 0;
            }

            currentDate = date;
            currentDayStreams += bucket.Streams;
            currentDaySeconds += bucket.Seconds;
        }

        if (currentDate is { } lastDate)
            FlushDay(lastDate, currentDayStreams, currentDaySeconds);

        var peak = 0;
        for (var h = 1; h < clock.Length; h++)
        {
            if (clock[h] > clock[peak])
                peak = h;
        }

        var nightStreams = 0;
        for (var h = 0; h < NightEndsBeforeHour; h++)
            nightStreams += clock[h];

        var mostRepeatedFact = mostRepeated is null
            ? null
            : new MostRepeated(
                mostRepeated.SongId,
                mostRepeatedMetadata?.Title ?? string.Empty,
                mostRepeatedMetadata?.Artist,
                DayKey(mostRepeated.LocalDate.Date),
                mostRepeated.Streams);

        var facts = new ListeningFacts(
            longestStreak,
            CurrentStreakFromSortedDates(activeDates, localNow.Date),
            busiestDate is { } bd ? new BusiestDay(DayKey(bd), busiestStreams) : null,
            mostRepeatedFact,
            totalStreams > 0 ? (double)nightStreams / totalStreams : null,
            peak);

        return (clock, weekdays, days, facts);
    }

    private static int Minutes(long seconds) => (int)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);

    private static string DayKey(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static IEnumerable<string> ArtistsOf(string? credit) =>
        string.IsNullOrWhiteSpace(credit)
            ? []
            : ArtistCreditNormalizer.SplitArtists(credit)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .DistinctBy(a => a, StringComparer.OrdinalIgnoreCase);

    private static (string Artist, string Album)? AlbumKeyOf(string? artist, string? albumArtist, string? album)
    {
        if (string.IsNullOrWhiteSpace(album))
            return null;
        var resolvedArtist = string.IsNullOrWhiteSpace(albumArtist) ? artist : albumArtist;
        return (resolvedArtist?.Trim() ?? string.Empty, album.Trim());
    }

    /// <summary>
    /// The run of consecutive days that ends today or yesterday: someone who has not yet played
    /// today has not lost their streak.
    /// </summary>
    private static int CurrentStreakFromSortedDates(List<DateTime> sortedDates, DateTime today)
    {
        var index = sortedDates.BinarySearch(today);
        if (index < 0)
            index = sortedDates.BinarySearch(today.AddDays(-1));
        if (index < 0)
            return 0;

        var expected = sortedDates[index];
        var length = 0;
        while (index >= 0 && sortedDates[index] == expected)
        {
            length++;
            index--;
            expected = expected.AddDays(-1);
        }

        return length;
    }

    private static int RepresentativeSong(Dictionary<int, (int Streams, DateTime Latest)> songs)
    {
        var bestSongId = 0;
        var bestStreams = -1;
        var bestLatest = DateTime.MinValue;
        foreach (var (songId, (streams, latest)) in songs)
        {
            if (streams > bestStreams || (streams == bestStreams && latest > bestLatest))
            {
                bestSongId = songId;
                bestStreams = streams;
                bestLatest = latest;
            }
        }

        return bestSongId;
    }

    internal static string MostCommonWeighted(Dictionary<string, int> counts)
    {
        string? best = null;
        var bestCount = -1;
        foreach (var (spelling, count) in counts)
        {
            if (count > bestCount || (count == bestCount && string.CompareOrdinal(spelling, best) < 0))
            {
                best = spelling;
                bestCount = count;
            }
        }

        return best!;
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private sealed class SongAccumulator(int streams, long seconds, DateTime latest)
    {
        public int Streams { get; set; } = streams;
        public long Seconds { get; set; } = seconds;
        public DateTime Latest { get; set; } = latest;
    }

    private sealed class ArtistAccumulator
    {
        public int Streams { get; private set; }
        public long Seconds { get; private set; }
        public DateTime Latest { get; private set; } = DateTime.MinValue;
        public Dictionary<string, int> Spellings { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, (int Streams, DateTime Latest)> Songs { get; } = new();

        public void Add(string spelling, int songId, int streams, long seconds, DateTime latest)
        {
            Streams += streams;
            Seconds += seconds;
            if (latest > Latest)
                Latest = latest;

            Spellings[spelling] = Spellings.GetValueOrDefault(spelling) + streams;
            if (Songs.TryGetValue(songId, out var existing))
                Songs[songId] = (existing.Streams + streams, latest > existing.Latest ? latest : existing.Latest);
            else
                Songs[songId] = (streams, latest);
        }
    }

    private sealed class AlbumAccumulator
    {
        public int Streams { get; private set; }
        public long Seconds { get; private set; }
        public DateTime Latest { get; private set; } = DateTime.MinValue;
        public Dictionary<string, int> AlbumSpellings { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> ArtistSpellings { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, (int Streams, DateTime Latest)> Songs { get; } = new();

        public void Add(string artist, string album, int songId, int streams, long seconds, DateTime latest)
        {
            Streams += streams;
            Seconds += seconds;
            if (latest > Latest)
                Latest = latest;

            AlbumSpellings[album] = AlbumSpellings.GetValueOrDefault(album) + streams;
            ArtistSpellings[artist] = ArtistSpellings.GetValueOrDefault(artist) + streams;
            if (Songs.TryGetValue(songId, out var existing))
                Songs[songId] = (existing.Streams + streams, latest > existing.Latest ? latest : existing.Latest);
            else
                Songs[songId] = (streams, latest);
        }
    }

    private sealed class GenreAccumulator
    {
        public int Streams { get; private set; }
        public Dictionary<string, int> Spellings { get; } = new(StringComparer.Ordinal);

        public void Add(string spelling, int streams)
        {
            Streams += streams;
            Spellings[spelling] = Spellings.GetValueOrDefault(spelling) + streams;
        }
    }

    private sealed record Ranked<T>(T Item, int Streams, long Seconds, DateTime Latest);

    private static IEnumerable<Ranked<T>> OrderByRank<T>(this IEnumerable<Ranked<T>> source) => source
        .OrderByDescending(r => r.Streams)
        .ThenByDescending(r => r.Seconds)
        .ThenByDescending(r => r.Latest);

    private sealed class PairComparer : IEqualityComparer<(string Artist, string Album)>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals((string Artist, string Album) x, (string Artist, string Album) y) =>
            string.Equals(x.Artist, y.Artist, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Album, y.Album, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Artist, string Album) value) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(value.Artist),
            StringComparer.OrdinalIgnoreCase.GetHashCode(value.Album));
    }
}
