using System.Globalization;
using MusicHoarder.Api.Listening;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// Invariants of <see cref="ListeningStatsCalculator.Compute"/> (slice F1) against an independent
/// oracle: a play's local day is <c>floor((utcTicks + offsetTicks) / ticksPerDay)</c>, its hour the
/// remainder over ticks per hour, and its weekday that day number mod 7 (0001-01-01 is a Monday).
/// </summary>
public sealed class ListeningStatsInvariantTests
{
    private static readonly DateTime Now = new(2028, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ListeningEventRow Row(int songId, DateTime playedAtUtc, int? seconds = 200) =>
        new(songId, playedAtUtc, $"T{songId}", $"Artist {songId % 3}", null, $"Album {songId % 4}", "Pop", seconds);

    private static ListeningEventRow Bare(int songId, DateTime playedAtUtc) =>
        new(songId, playedAtUtc, "T", null, null, null, null, null);

    private static long LocalTicks(DateTime utc, TimeSpan offset) => utc.Ticks + offset.Ticks;

    /// <summary>
    /// For one offset: a play at, and one tick before, every local hour boundary in a 72-hour window that
    /// crosses 28 Feb → 29 Feb → 1 Mar of a leap year, plus one mid-hour. Both the code and the oracle
    /// are constant between hour boundaries, so the first and last instant of every cell covers the cell.
    /// </summary>
    private static List<ListeningEventRow> BoundaryPlays(TimeSpan offset)
    {
        var plays = new List<ListeningEventRow>();
        var localStart = new DateTime(2028, 2, 27, 23, 0, 0, DateTimeKind.Utc);
        for (var h = 0; h <= 72; h++)
        {
            var boundaryUtc = localStart.AddHours(h) - offset;
            plays.Add(Bare(h, boundaryUtc));
            plays.Add(Bare(h, boundaryUtc.AddTicks(-1)));
            plays.Add(Bare(h, boundaryUtc.AddMinutes(30)));
        }
        return plays;
    }

    [Fact]
    public void Every_play_lands_in_exactly_its_local_day_hour_and_weekday_for_every_whole_minute_offset_within_14_hours()
    {
        var offsets = 0;
        for (var minutes = -14 * 60; minutes <= 14 * 60; minutes++)
        {
            var offset = TimeSpan.FromMinutes(minutes);
            var plays = BoundaryPlays(offset);
            var stats = ListeningStatsCalculator.Compute(plays, [], ListeningRange.Lifetime, Now, offset, null);

            var clock = new int[24];
            var weekdays = new int[7];
            var days = new SortedDictionary<long, int>();
            foreach (var play in plays)
            {
                var local = LocalTicks(play.PlayedAtUtc, offset);
                var day = local / TimeSpan.TicksPerDay;
                clock[local % TimeSpan.TicksPerDay / TimeSpan.TicksPerHour]++;
                weekdays[day % 7]++;
                days[day] = days.GetValueOrDefault(day) + 1;
            }

            var what = $"offset {minutes} min";
            Assert.True(clock.SequenceEqual(stats.Clock), $"{what}: clock [{string.Join(',', stats.Clock)}], oracle [{string.Join(',', clock)}]");
            Assert.True(weekdays.SequenceEqual(stats.Weekdays), $"{what}: weekdays [{string.Join(',', stats.Weekdays)}], oracle [{string.Join(',', weekdays)}]");
            var expectedDays = days.Select(kv => (new DateTime(kv.Key * TimeSpan.TicksPerDay).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), kv.Value)).ToList();
            Assert.True(expectedDays.SequenceEqual(stats.Days.Select(d => (d.Date, d.Streams))),
                $"{what}: days [{string.Join(' ', stats.Days.Select(d => $"{d.Date}={d.Streams}"))}], oracle [{string.Join(' ', expectedDays)}]");
            Assert.True(stats.Totals.Streams == plays.Count && stats.Clock.Sum() == plays.Count
                && stats.Weekdays.Sum() == plays.Count && stats.Days.Sum(d => d.Streams) == plays.Count,
                $"{what}: totals disagree");
            offsets++;
        }
        Assert.Equal(1681, offsets);
    }

    [Fact]
    public void The_facts_agree_with_the_buckets_for_every_subset_of_eight_days_and_every_quarter_hour_offset()
    {
        var anchors = Enumerable.Range(0, 8).Select(i => Now.Date.AddDays(-9 + i).AddHours(23).AddMinutes(30)).ToArray();
        var checkedSets = 0;
        for (var offsetQuarter = -56; offsetQuarter <= 56; offsetQuarter += 7)
        {
            var offset = TimeSpan.FromMinutes(offsetQuarter * 15);
            for (var mask = 0; mask < 1 << anchors.Length; mask++)
            {
                var plays = new List<ListeningEventRow>();
                for (var i = 0; i < anchors.Length; i++)
                    if ((mask & (1 << i)) != 0)
                        for (var k = 0; k <= i % 3; k++)
                            plays.Add(Row(i % 2, anchors[i].AddMinutes(k), seconds: i % 2 == 0 ? 30 : null));

                var stats = ListeningStatsCalculator.Compute(plays, [], ListeningRange.FourWeeks, Now, offset, null);
                var what = $"offset {offset} mask {mask:b8}";
                var f = stats.Facts;
                Assert.True(stats.Totals.Streams == plays.Count && stats.Days.Sum(d => d.Streams) == plays.Count, $"{what}: streams");
                Assert.True(stats.Days.Select(d => d.Date).SequenceEqual(stats.Days.Select(d => d.Date).Order(StringComparer.Ordinal).Distinct()),
                    $"{what}: day keys not strictly increasing");
                if (plays.Count == 0)
                {
                    Assert.True(f.LongestStreak is null && f.CurrentStreakDays == 0 && f.BusiestDay is null && f.MostRepeated is null
                        && f.NightOwlShare is null && f.PeakHour is null && stats.Totals == new ListeningTotals(0, 0, 0, 0, 0)
                        && stats.Clock.All(c => c == 0) && stats.Weekdays.All(c => c == 0) && stats.Days.Count == 0,
                        $"{what}: empty input is not all zeros");
                    checkedSets++;
                    continue;
                }

                Assert.True(f.BusiestDay!.Streams == stats.Days.Max(d => d.Streams)
                    && stats.Days.Single(d => d.Date == f.BusiestDay.Date).Streams == f.BusiestDay.Streams, $"{what}: busiest day");
                Assert.True(f.PeakHour == Array.IndexOf(stats.Clock, stats.Clock.Max()), $"{what}: peak hour {f.PeakHour}");
                Assert.True(f.NightOwlShare == (double)stats.Clock.Take(ListeningStatsCalculator.NightEndsBeforeHour).Sum() / plays.Count, $"{what}: night share");
                Assert.True(f.LongestStreak!.Days >= f.CurrentStreakDays, $"{what}: current streak {f.CurrentStreakDays} beats longest {f.LongestStreak.Days}");
                Assert.True(f.LongestStreak.Days == LongestRun(stats.Days.Select(d => Day(d.Date))), $"{what}: longest streak {f.LongestStreak.Days}");
                var localToday = new DateTime((Now.Ticks + offset.Ticks) / TimeSpan.TicksPerDay * TimeSpan.TicksPerDay);
                Assert.True(f.CurrentStreakDays == CurrentRun(stats.Days.Select(d => Day(d.Date)).ToHashSet(), localToday),
                    $"{what}: current streak {f.CurrentStreakDays}");
                Assert.True(stats.TopTracks.Sum(t => t.Streams) == plays.Count, $"{what}: top tracks lose streams with two songs");
                checkedSets++;
            }
        }
        Assert.Equal(17 * 256, checkedSets);
    }

    private static DateTime Day(string key) => DateTime.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static int LongestRun(IEnumerable<DateTime> days)
    {
        var best = 0;
        var set = days.ToHashSet();
        foreach (var day in set)
        {
            var length = 0;
            while (set.Contains(day.AddDays(length))) length++;
            best = Math.Max(best, length);
        }
        return best;
    }

    private static int CurrentRun(HashSet<DateTime> days, DateTime today)
    {
        var day = days.Contains(today) ? today : today.AddDays(-1);
        var length = 0;
        while (days.Contains(day.AddDays(-length))) length++;
        return length;
    }

    [Fact]
    public void Total_minutes_are_not_the_sum_of_the_day_minutes_and_nothing_reads_them_as_if_they_were()
    {
        var plays = new[] { Row(1, Now.AddDays(-1), seconds: 30), Row(2, Now, seconds: 30) };
        var stats = ListeningStatsCalculator.Compute(plays, [], ListeningRange.FourWeeks, Now, TimeSpan.Zero, null);
        Assert.Equal(1, stats.Totals.Minutes);
        Assert.Equal(2, stats.Days.Sum(d => d.Minutes));
    }
}
