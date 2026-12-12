using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Listening;

public sealed class ListeningStatsRollupTests
{
    internal static readonly DateTime FixedNow = new(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
    private static CurrentUser Admin => new(TestUsers.OwnerId, "admin@test.local", UserRole.Admin, "Admin");

    [Theory]
    [InlineData("4w", 0)]
    [InlineData("4w", 120)]
    [InlineData("4w", -480)]
    [InlineData("4w", 330)]
    [InlineData("6m", -300)]
    [InlineData("1y", 540)]
    [InlineData("all", 0)]
    [InlineData("all", 120)]
    [InlineData("all", -480)]
    [InlineData("all", 999)]
    [InlineData("all", -999)]
    public async Task Sql_rollups_match_legacy_in_memory_calculation_across_ranges_and_offsets(
        string range, int utcOffsetMinutes)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using (var seed = new MusicHoarderDbContext(options))
        {
            SeedParityDataset(seed, FixedNow);
            await seed.SaveChangesAsync();
        }

        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Admin));
        var actual = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStatsAt(db, FixedNow, CancellationToken.None, range, utcOffsetMinutes)).Value!;
        var expected = await LegacyListeningStatsReference.ComputeFromDbAsync(
            db, FixedNow, range, utcOffsetMinutes, CancellationToken.None);

        AssertStatsEqual(expected, actual);
    }

    [Fact]
    public async Task Empty_database_returns_zeroed_stats_and_no_skips()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Admin));
        var stats = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStatsAt(db, FixedNow, CancellationToken.None, "4w", 60)).Value!;

        Assert.Equal(0, stats.Totals.Streams);
        Assert.Null(stats.TrackingSinceUtc);
        Assert.Empty(stats.Recent);
        Assert.Equal(SkipStats.None, stats.Skips);
    }

    [Fact]
    public async Task Skips_without_any_plays_still_compute_skip_stats()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.SongSkips.AddRange(
                SongSkip.From(TestUsers.OwnerId, Guid.NewGuid(), 42,
                    new SongTags("Skipped Only", "Artist A feat. Artist B", null, "Alb", "Pop", 200),
                    FixedNow.AddDays(-1), 12.5, SkipSource.App),
                SongSkip.From(TestUsers.OwnerId, Guid.NewGuid(), 42,
                    new SongTags("Skipped Only", "Artist A feat. Artist B", null, "Alb", "Pop", 200),
                    FixedNow.AddHours(-2), 27.5, SkipSource.System));
            await seed.SaveChangesAsync();
        }

        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(Admin));
        var stats = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStatsAt(db, FixedNow, CancellationToken.None, "4w", 0)).Value!;

        Assert.Equal(0, stats.Totals.Streams);
        Assert.Null(stats.TrackingSinceUtc);
        Assert.Equal(2, stats.Skips.Total);
        var track = Assert.Single(stats.Skips.TopTracks);
        Assert.Equal(42, track.SongId);
        Assert.Equal(0, track.Plays);
        Assert.Equal(20.0, track.MedianPositionSeconds);
        Assert.Equal(2, stats.Skips.TopArtists.Count);
    }

    internal static void AssertStatsEqual(ListeningStats expected, ListeningStats actual)
    {
        var expectedJson = JsonSerializer.Serialize(expected);
        var actualJson = JsonSerializer.Serialize(actual);
        Assert.Equal(expectedJson, actualJson);
    }

    /// <summary>
    /// Seeds a rich dataset exercising non-UTC midnight boundaries, multi-artist credits, case
    /// spelling ties, multi-genre tags, metadata changes between a repeated day and a later play,
    /// null durations/albums/genres/positions, ties, skips, and multi-tenant isolation.
    /// </summary>
    internal static void SeedParityDataset(MusicHoarderDbContext db, DateTime nowUtc)
    {
        var owner = TestUsers.OwnerId;
        var friend = TestUsers.FriendId;

        var plays = new List<ListeningEvent>
        {
            // Song 1: repeated 4 times on 2026-11-10 UTC with an older title, then re-tagged later
            Play(owner, 1, nowUtc.AddDays(-7).AddHours(-11), "Old Title 1", "Drake feat. Future", "Drake", "Rec", "Hip Hop; Rap", 185),
            Play(owner, 1, nowUtc.AddDays(-7).AddHours(-10), "Old Title 1", "Drake feat. Future", "Drake", "Rec", "Hip Hop; Rap", 185),
            Play(owner, 1, nowUtc.AddDays(-7).AddHours(-9), "Old Title 1 v2", "Drake feat. Future", "Drake", "Rec", "Hip Hop; Rap", 185),
            Play(owner, 1, nowUtc.AddDays(-7).AddHours(-8), "Old Title 1 v2", "Drake feat. Future", "Drake", "Rec", "Hip Hop; Rap", 185),
            Play(owner, 1, nowUtc.AddDays(-1).AddHours(11).AddMinutes(30), "New Title 1", "Drake feat. Future", "Drake", "Rec", "Hip Hop; Rap", 190),

            // Song 2: case variations on artist and album, crosses midnight for positive/negative offsets
            Play(owner, 2, nowUtc.AddDays(-2).AddHours(11).AddMinutes(45), "Song 2", "Future", null, "rec", "rap; Trap", 210),
            Play(owner, 2, nowUtc.AddDays(-2).AddHours(-11).AddMinutes(-30), "Song 2", "FUTURE", null, "REC", "RAP", null),
            Play(owner, 2, nowUtc.AddDays(-1).AddHours(-10), "Song 2", "Future", null, "Rec", "rap", 210),
            Play(owner, 2, nowUtc.AddHours(-1), "Song 2 Latest", "Future", "Drake", "Rec", "Hip Hop", 210),

            // Song 3: consecutive streak days + night owl hours
            Play(owner, 3, nowUtc.AddDays(-5).AddHours(-10), "Night Track", "Daft Punk", null, "Discovery", "Electronic; House", 320),
            Play(owner, 3, nowUtc.AddDays(-4).AddHours(-9), "Night Track", "Daft Punk", null, "Discovery", "Electronic; House", 320),
            Play(owner, 3, nowUtc.AddDays(-3).AddHours(-8), "Night Track", "Daft Punk", null, "Discovery", "Electronic; House", 320),

            // Song 4: null album & null artist & null genre
            Play(owner, 4, nowUtc.AddDays(-6).AddHours(2), "Mystery", null, null, null, null, 95),
            Play(owner, 4, nowUtc.AddDays(-6).AddHours(3), "Mystery", null, null, null, null, 95),

            // Songs 5..16: exceed top-10 / top-12 caps with deliberate ties in streams & duration
            Play(owner, 5, nowUtc.AddDays(-10), "T5", "Artist 5", null, "Album 5", "G5; G15", 120),
            Play(owner, 6, nowUtc.AddDays(-10).AddMinutes(5), "T6", "Artist 6", null, "Album 6", "G6", 120),
            Play(owner, 7, nowUtc.AddDays(-11), "T7", "Artist 7", null, "Album 7", "G7", 300),
            Play(owner, 8, nowUtc.AddDays(-12), "T8", "Artist 8", null, "Album 8", "G8", 240),
            Play(owner, 9, nowUtc.AddDays(-13), "T9", "Artist 9", null, "Album 9", "G9", 180),
            Play(owner, 10, nowUtc.AddDays(-14), "T10", "Artist 10", null, "Album 10", "G10", 180),
            Play(owner, 11, nowUtc.AddDays(-15), "T11", "Artist 11", null, "Album 11", "G11", 180),
            Play(owner, 12, nowUtc.AddDays(-16), "T12", "Artist 12", null, "Album 12", "G12", 180),
            Play(owner, 13, nowUtc.AddDays(-17), "T13", "Artist 13", null, "Album 13", "G13", 180),
            Play(owner, 14, nowUtc.AddDays(-18), "T14", "Artist 14", null, "Album 14", "G14", 180),

            // Older plays outside 4w, inside 6m / 1y / all
            Play(owner, 20, nowUtc.AddDays(-60), "Six Months Song", "Drake feat. Future", "Drake", "Old Album", "Rap", 200),
            Play(owner, 20, nowUtc.AddDays(-60).AddHours(1), "Six Months Song", "Drake feat. Future", "Drake", "Old Album", "Rap", 200),
            Play(owner, 21, nowUtc.AddDays(-250), "Year Song", "Daft Punk", null, "Homework", "House", 250),
            Play(owner, 22, nowUtc.AddYears(-2), "Lifetime Song", "Legacy Artist", null, "Legacy Album", "Jazz", 400),

            // Another tenant's plays (must never leak into Owner's stats)
            Play(friend, 1, nowUtc.AddHours(-1), "Friend Song", "Friend Artist", null, "Friend Album", "Rock", 500),
            Play(friend, 99, nowUtc.AddHours(-2), "Friend Song 2", "Drake", null, "Rec", "Rap", 500),
        };

        var skips = new List<SongSkip>
        {
            Skip(owner, 1, nowUtc.AddDays(-2), 10.0, "Old Skip Title 1", "Drake feat. Future", "Rec"),
            Skip(owner, 1, nowUtc.AddDays(-1), 30.0, "Latest Skip Title 1", "Drake feat. Future", "Rec"),
            Skip(owner, 1, nowUtc.AddDays(-1).AddMinutes(10), 20.0, "Latest Skip Title 1", "Drake feat. Future", "Rec"),
            Skip(owner, 2, nowUtc.AddDays(-3), 15.0, "Song 2", "future", "Rec"),
            Skip(owner, 2, nowUtc.AddDays(-1), 25.0, "Song 2", "Future", "Rec"),
            Skip(owner, 2, nowUtc.AddDays(-1).AddMinutes(5), null, "Song 2", "FUTURE", "Rec"),
            Skip(owner, 3, nowUtc.AddDays(-4), null, "Night Track", "Daft Punk", "Discovery"),
            Skip(owner, 4, nowUtc.AddDays(-4), 5.0, "Mystery", null, null),
            // Tie on skip count (1) and timestamp -> SongId ascending tie-break
            Skip(owner, 30, nowUtc.AddDays(-5), 8.0, "Tie 30", "Artist Tie", "Alb"),
            Skip(owner, 29, nowUtc.AddDays(-5), 9.0, "Tie 29", "Artist Tie", "Alb"),
            // Older skips outside 4w
            Skip(owner, 20, nowUtc.AddDays(-60), 12.0, "Six Months Song", "Drake feat. Future", "Old Album"),
            Skip(owner, 22, nowUtc.AddYears(-2), 45.0, "Lifetime Song", "Legacy Artist", "Legacy Album"),
            // Friend's skip (must never leak)
            Skip(friend, 1, nowUtc.AddHours(-1), 1.0, "Friend Skip", "Friend Artist", "Friend Album"),
        };

        db.ListeningEvents.AddRange(plays);
        db.SongSkips.AddRange(skips);
    }

    private static ListeningEvent Play(
        Guid userId, int songId, DateTime atUtc, string title, string? artist, string? albumArtist,
        string? album, string? genre, int? seconds) => new()
        {
            UserId = userId,
            SongId = songId,
            PlayedAtUtc = atUtc,
            Title = title,
            Artist = artist,
            AlbumArtist = albumArtist,
            Album = album,
            Genre = genre,
            DurationSeconds = seconds,
        };

    private static SongSkip Skip(
        Guid userId, int songId, DateTime atUtc, double? position, string title, string? artist, string? album) =>
        SongSkip.From(
            userId, Guid.NewGuid(), songId, new SongTags(title, artist, null, album, null, 200),
            atUtc, position, SkipSource.App);
}

/// <summary>
/// Independent reference implementation of the legacy unaggregated in-memory calculation used by
/// parity and benchmark tests to verify identical output and measure improvements.
/// </summary>
internal static class LegacyListeningStatsReference
{
    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);

    public static async Task<ListeningStats> ComputeFromDbAsync(
        MusicHoarderDbContext db, DateTime nowUtc, string range, int utcOffsetMinutes, CancellationToken ct)
    {
        if (!ListeningRanges.TryParse(range, out var parsed))
            throw new ArgumentException($"Invalid range: {range}", nameof(range));

        var offset = TimeSpan.FromMinutes(utcOffsetMinutes);
        if (offset > MaxOffset) offset = MaxOffset;
        if (offset < -MaxOffset) offset = -MaxOffset;

        var from = parsed.FromUtc(nowUtc);

        var inRange = db.ListeningEvents.AsNoTracking();
        if (from is { } start)
            inRange = inRange.Where(e => e.PlayedAtUtc >= start);

        var events = await inRange
            .Select(e => new ListeningEventRow(
                e.SongId, e.PlayedAtUtc, e.Title, e.Artist, e.AlbumArtist, e.Album, e.Genre, e.DurationSeconds))
            .ToListAsync(ct);

        var recent = await db.ListeningEvents.AsNoTracking()
            .OrderByDescending(e => e.PlayedAtUtc).ThenByDescending(e => e.Id)
            .Take(ListeningStatsCalculator.RecentLimit)
            .Select(e => new ListeningEventRow(
                e.SongId, e.PlayedAtUtc, e.Title, e.Artist, e.AlbumArtist, e.Album, e.Genre, e.DurationSeconds))
            .ToListAsync(ct);

        var first = await db.ListeningEvents.AsNoTracking()
            .MinAsync(e => (DateTime?)e.PlayedAtUtc, ct);

        var skipQuery = db.SongSkips.AsNoTracking();
        if (from is { } since)
            skipQuery = skipQuery.Where(s => s.SkippedAtUtc >= since);
        var skips = await skipQuery
            .Select(s => new SkipRow(s.SongId, s.SkippedAtUtc, s.PositionSeconds, s.Title, s.Artist, s.Album))
            .ToListAsync(ct);

        var stats = ComputeInMemory(events, recent, parsed, nowUtc, offset, first);
        return stats with { Skips = ComputeSkipsInMemory(skips, events) };
    }

    private static ListeningStats ComputeInMemory(
        IReadOnlyList<ListeningEventRow> events,
        IReadOnlyList<ListeningEventRow> recent,
        ListeningRange range,
        DateTime nowUtc,
        TimeSpan utcOffset,
        DateTime? firstPlayAtUtc)
    {
        var plays = events.Select(e => (Row: e, Local: e.PlayedAtUtc + utcOffset)).ToList();

        var clock = new int[24];
        var weekdays = new int[7];
        foreach (var p in plays)
        {
            clock[p.Local.Hour]++;
            weekdays[((int)p.Local.DayOfWeek + 6) % 7]++;
        }

        var days = plays
            .GroupBy(p => p.Local.Date)
            .OrderBy(g => g.Key)
            .Select(g => new ListeningDay(DayKey(g.Key), g.Count(), Minutes(g.Sum(p => (long)(p.Row.DurationSeconds ?? 0)))))
            .ToList();

        var totals = new ListeningTotals(
            plays.Count,
            Minutes(plays.Sum(p => (long)(p.Row.DurationSeconds ?? 0))),
            plays.Select(p => p.Row.SongId).Distinct().Count(),
            plays.SelectMany(p => ArtistsOf(p.Row.Artist)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            plays.Select(p => AlbumKeyOf(p.Row)).Where(k => k is not null).Select(k => k!.Value)
                .Distinct(PairComparer.Instance).Count());

        var topTracks = plays
            .GroupBy(p => p.Row.SongId)
            .Select(g => (Group: g, Streams: g.Count(), Seconds: g.Sum(p => (long)(p.Row.DurationSeconds ?? 0)), Latest: g.Max(p => p.Row.PlayedAtUtc)))
            .OrderByDescending(x => x.Streams).ThenByDescending(x => x.Seconds).ThenByDescending(x => x.Latest)
            .Take(ListeningStatsCalculator.TopTracksLimit)
            .Select(x =>
            {
                var latest = x.Group.MaxBy(p => p.Row.PlayedAtUtc).Row;
                return new TopTrack(x.Group.Key, latest.Title, latest.Artist, latest.Album, x.Streams, Minutes(x.Seconds));
            })
            .ToList();

        var topArtists = plays
            .SelectMany(p => ArtistsOf(p.Row.Artist).Select(a => (Artist: a, Play: p)))
            .GroupBy(x => x.Artist, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Group: g, Streams: g.Count(), Seconds: g.Sum(x => (long)(x.Play.Row.DurationSeconds ?? 0)), Latest: g.Max(x => x.Play.Row.PlayedAtUtc)))
            .OrderByDescending(x => x.Streams).ThenByDescending(x => x.Seconds).ThenByDescending(x => x.Latest)
            .Take(ListeningStatsCalculator.TopArtistsLimit)
            .Select(x => new TopArtist(
                MostCommon(x.Group.Select(i => i.Artist)),
                x.Streams,
                Minutes(x.Seconds),
                RepresentativeSong(x.Group.Select(i => i.Play))))
            .ToList();

        var topAlbums = plays
            .Select(p => AlbumKeyOf(p.Row) is { } k ? (Artist: k.Artist, Album: k.Album, Play: p) : default)
            .Where(x => x.Album is not null)
            .GroupBy(x => (x.Artist, x.Album), PairComparer.Instance)
            .Select(g => (Group: g, Streams: g.Count(), Seconds: g.Sum(x => (long)(x.Play.Row.DurationSeconds ?? 0)), Latest: g.Max(x => x.Play.Row.PlayedAtUtc)))
            .OrderByDescending(x => x.Streams).ThenByDescending(x => x.Seconds).ThenByDescending(x => x.Latest)
            .Take(ListeningStatsCalculator.TopAlbumsLimit)
            .Select(x =>
            {
                var artist = MostCommon(x.Group.Select(i => i.Artist));
                return new TopAlbum(
                    MostCommon(x.Group.Select(i => i.Album)),
                    artist.Length == 0 ? null : artist,
                    x.Streams,
                    Minutes(x.Seconds),
                    RepresentativeSong(x.Group.Select(i => i.Play)));
            })
            .ToList();

        var topGenres = plays
            .SelectMany(p => MultiValue.Split(p.Row.Genre).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TopGenre(MostCommon(g), g.Count()))
            .OrderByDescending(g => g.Streams)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(ListeningStatsCalculator.TopGenresLimit)
            .ToList();

        ListeningFacts facts;
        if (plays.Count == 0)
        {
            facts = new ListeningFacts(null, 0, null, null, null, null);
        }
        else
        {
            var dayCounts = plays.GroupBy(p => p.Local.Date).ToDictionary(g => g.Key, g => g.Count());
            var busiest = dayCounts.OrderByDescending(d => d.Value).ThenByDescending(d => d.Key).First();
            var repeated = plays
                .GroupBy(p => (p.Row.SongId, p.Local.Date))
                .Select(g => (g.Key.Date, Streams: g.Count(), Row: g.MaxBy(p => p.Row.PlayedAtUtc).Row))
                .Where(g => g.Streams >= 2)
                .OrderByDescending(g => g.Streams)
                .ThenByDescending(g => g.Date)
                .FirstOrDefault();

            var peak = 0;
            for (var h = 1; h < clock.Length; h++)
                if (clock[h] > clock[peak]) peak = h;

            var night = plays.Count(p => p.Local.Hour < ListeningStatsCalculator.NightEndsBeforeHour);
            facts = new ListeningFacts(
                LongestRun(dayCounts.Keys),
                CurrentStreak(dayCounts.Keys, (nowUtc + utcOffset).Date),
                new BusiestDay(DayKey(busiest.Key), busiest.Value),
                repeated.Streams >= 2
                    ? new MostRepeated(repeated.Row.SongId, repeated.Row.Title, repeated.Row.Artist, DayKey(repeated.Date), repeated.Streams)
                    : null,
                (double)night / plays.Count,
                peak);
        }

        return new ListeningStats(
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
            recent.OrderByDescending(e => e.PlayedAtUtc).Take(ListeningStatsCalculator.RecentLimit)
                .Select(e => new RecentStream(e.SongId, e.Title, e.Artist, e.Album, e.PlayedAtUtc))
                .ToList(),
            SkipStats.None);
    }

    private static SkipStats ComputeSkipsInMemory(IReadOnlyList<SkipRow> skips, IReadOnlyList<ListeningEventRow> plays)
    {
        if (skips.Count == 0)
            return SkipStats.None;

        var playsBySong = plays.GroupBy(p => p.SongId).ToDictionary(g => g.Key, g => g.Count());
        var playsByArtist = plays
            .SelectMany(p => ArtistsOf(p.Artist))
            .GroupBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var topTracks = skips
            .GroupBy(s => s.SongId)
            .Select(g => (Group: g, Latest: g.MaxBy(s => s.SkippedAtUtc)!))
            .OrderByDescending(x => x.Group.Count())
            .ThenByDescending(x => x.Latest.SkippedAtUtc)
            .ThenBy(x => x.Group.Key)
            .Take(SkipStatsCalculator.TopTracksLimit)
            .Select(x => new SkipTrack(
                x.Group.Key, x.Latest.Title, x.Latest.Artist, x.Latest.Album,
                x.Group.Count(),
                playsBySong.GetValueOrDefault(x.Group.Key),
                Median(x.Group.Where(s => s.PositionSeconds is not null).Select(s => s.PositionSeconds!.Value))))
            .ToList();

        var topArtists = skips
            .SelectMany(s => ArtistsOf(s.Artist).Select(a => (Artist: a, Skip: s)))
            .GroupBy(x => x.Artist, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Group: g, Latest: g.Max(x => x.Skip.SkippedAtUtc)))
            .OrderByDescending(x => x.Group.Count())
            .ThenByDescending(x => x.Latest)
            .ThenBy(x => x.Group.Key, StringComparer.OrdinalIgnoreCase)
            .Take(SkipStatsCalculator.TopArtistsLimit)
            .Select(x => new SkipArtist(
                MostCommon(x.Group.Select(g => g.Artist)),
                x.Group.Count(),
                playsByArtist.GetValueOrDefault(x.Group.Key)))
            .ToList();

        return new SkipStats(skips.Count, topTracks, topArtists);
    }

    private static int Minutes(long seconds) => (int)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);
    private static string DayKey(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static IEnumerable<string> ArtistsOf(string? credit) =>
        string.IsNullOrWhiteSpace(credit)
            ? []
            : ArtistCreditNormalizer.SplitArtists(credit)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .DistinctBy(a => a, StringComparer.OrdinalIgnoreCase);

    private static (string Artist, string Album)? AlbumKeyOf(ListeningEventRow row)
    {
        if (string.IsNullOrWhiteSpace(row.Album))
            return null;
        var artist = string.IsNullOrWhiteSpace(row.AlbumArtist) ? row.Artist : row.AlbumArtist;
        return (artist?.Trim() ?? string.Empty, row.Album.Trim());
    }

    private static int RepresentativeSong(IEnumerable<(ListeningEventRow Row, DateTime Local)> plays) => plays
        .GroupBy(p => p.Row.SongId)
        .OrderByDescending(g => g.Count())
        .ThenByDescending(g => g.Max(p => p.Row.PlayedAtUtc))
        .First().Key;

    private static string MostCommon(IEnumerable<string> spellings) => spellings
        .GroupBy(s => s, StringComparer.Ordinal)
        .OrderByDescending(g => g.Count())
        .ThenBy(g => g.Key, StringComparer.Ordinal)
        .First().Key;

    private static LongestStreak? LongestRun(IEnumerable<DateTime> days)
    {
        LongestStreak? best = null;
        DateTime? start = null;
        DateTime? previous = null;
        var length = 0;
        foreach (var day in days.Order())
        {
            if (previous is { } p && day == p.AddDays(1))
                length++;
            else
            {
                start = day;
                length = 1;
            }
            previous = day;
            if (best is null || length >= best.Days)
                best = new LongestStreak(length, DayKey(start!.Value), DayKey(day));
        }
        return best;
    }

    private static int CurrentStreak(IEnumerable<DateTime> days, DateTime today)
    {
        var set = days.ToHashSet();
        var day = set.Contains(today) ? today : today.AddDays(-1);
        var length = 0;
        while (set.Contains(day))
        {
            length++;
            day = day.AddDays(-1);
        }
        return length;
    }

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return null;
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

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
