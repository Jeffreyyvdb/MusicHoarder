using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Listening;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Listening;

public class SkipStatsCalculatorTests
{
    private static readonly DateTime Day = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

    private static SkipRow Skip(int songId, int minute, double? position = 10, string? artist = "Artist") =>
        new(songId, Day.AddMinutes(minute), position, $"Song {songId}", artist, "Album");

    private static ListeningEventRow Play(int songId, string? artist = "Artist") =>
        new(songId, Day, $"Song {songId}", artist, null, "Album", null, 200);

    [Fact]
    public void No_skips_gives_the_empty_block()
    {
        var stats = SkipStatsCalculator.Compute([], [Play(1)]);

        Assert.Equal(0, stats.Total);
        Assert.Empty(stats.TopTracks);
        Assert.Empty(stats.TopArtists);
    }

    [Fact]
    public void Tracks_are_ranked_by_skips_with_their_plays_and_median_position()
    {
        var stats = SkipStatsCalculator.Compute(
            [Skip(1, 0, 10), Skip(1, 1, 30), Skip(1, 2, 20), Skip(2, 3, 5), Skip(2, 4, null)],
            [Play(1), Play(1), Play(1), Play(1), Play(2), Play(3)]);

        Assert.Equal(5, stats.Total);
        Assert.Collection(
            stats.TopTracks,
            first =>
            {
                Assert.Equal(1, first.SongId);
                Assert.Equal(3, first.Skips);
                Assert.Equal(4, first.Plays);
                Assert.Equal(20, first.MedianPositionSeconds);
                Assert.Equal("Song 1", first.Title);
            },
            second =>
            {
                Assert.Equal(2, second.SongId);
                Assert.Equal(2, second.Skips);
                Assert.Equal(1, second.Plays);
                Assert.Equal(5, second.MedianPositionSeconds);
            });
    }

    [Fact]
    public void An_even_count_of_positions_takes_the_mean_of_the_middle_two_and_none_gives_null()
    {
        var stats = SkipStatsCalculator.Compute(
            [Skip(1, 0, 10), Skip(1, 1, 31), Skip(2, 2, null)], []);

        Assert.Equal(20.5, stats.TopTracks.Single(t => t.SongId == 1).MedianPositionSeconds);
        Assert.Null(stats.TopTracks.Single(t => t.SongId == 2).MedianPositionSeconds);
        Assert.Equal(0, stats.TopTracks[0].Plays);
    }

    [Fact]
    public void Equal_skip_counts_order_by_the_latest_skip_then_song_id()
    {
        var stats = SkipStatsCalculator.Compute(
            [Skip(7, 5), Skip(3, 9), Skip(5, 9), Skip(4, 1)], []);

        Assert.Equal([3, 5, 7, 4], stats.TopTracks.Select(t => t.SongId));
    }

    [Fact]
    public void Lists_are_capped_at_ten()
    {
        var skips = Enumerable.Range(1, 15).Select(i => Skip(i, i, artist: $"Artist {i}")).ToList();

        var stats = SkipStatsCalculator.Compute(skips, []);

        Assert.Equal(15, stats.Total);
        Assert.Equal(10, stats.TopTracks.Count);
        Assert.Equal(10, stats.TopArtists.Count);
    }

    [Fact]
    public void Artists_split_credits_like_plays_do_and_count_plays_the_same_way()
    {
        var stats = SkipStatsCalculator.Compute(
            [Skip(1, 0, artist: "Drake feat. Future"), Skip(2, 1, artist: "future"), Skip(3, 2, artist: "Drake")],
            [Play(1, "Drake feat. Future"), Play(2, "Future"), Play(2, "Future"), Play(4, "Someone")]);

        Assert.Collection(
            stats.TopArtists,
            a =>
            {
                Assert.Equal("Drake", a.Name);
                Assert.Equal(2, a.Skips);
                Assert.Equal(1, a.Plays);
            },
            a =>
            {
                Assert.Equal("Future", a.Name, ignoreCase: true);
                Assert.Equal(2, a.Skips);
                Assert.Equal(3, a.Plays);
            });
    }

    [Fact]
    public void A_skip_with_no_artist_counts_for_no_artist()
    {
        var stats = SkipStatsCalculator.Compute([Skip(1, 0, artist: null)], []);

        Assert.Equal(1, stats.Total);
        Assert.Single(stats.TopTracks);
        Assert.Empty(stats.TopArtists);
    }

    [Fact]
    public async Task The_stats_endpoint_filters_skips_by_range_and_by_listener()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var seed = new MusicHoarderDbContext(options))
        {
            seed.SongSkips.AddRange(
                Stored(TestUsers.OwnerId, 1, DateTime.UtcNow.AddDays(-2)),
                Stored(TestUsers.OwnerId, 1, DateTime.UtcNow.AddDays(-3)),
                Stored(TestUsers.OwnerId, 2, DateTime.UtcNow.AddDays(-100)),
                Stored(TestUsers.FriendId, 1, DateTime.UtcNow.AddDays(-1)));
            seed.ListeningEvents.Add(new ListeningEvent
            {
                UserId = TestUsers.OwnerId, SongId = 1, Title = "Song 1", PlayedAtUtc = DateTime.UtcNow.AddDays(-2),
                Artist = "Artist",
            });
            await seed.SaveChangesAsync();
        }

        var admin = new CurrentUser(TestUsers.OwnerId, "a@test.local", UserRole.Admin, "Admin");
        await using var db = new MusicHoarderDbContext(options, new TestCurrentUserAccessor(admin));

        var month = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStats(db, CancellationToken.None, "4w", 0)).Value!;
        var lifetime = Assert.IsType<Ok<ListeningStats>>(
            await ListeningEndpoints.GetStats(db, CancellationToken.None, "all", 0)).Value!;

        Assert.Equal(2, month.Skips.Total);
        var track = Assert.Single(month.Skips.TopTracks);
        Assert.Equal(1, track.Plays);
        Assert.Equal(3, lifetime.Skips.Total);
    }

    private static SongSkip Stored(Guid user, int songId, DateTime at) =>
        SongSkip.From(
            user, Guid.NewGuid(), songId, new SongTags($"Song {songId}", "Artist", null, "Album", null, 200), at, 10,
            SkipSource.App);
}
