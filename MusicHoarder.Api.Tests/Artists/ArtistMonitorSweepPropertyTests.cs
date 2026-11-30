using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artists;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Deezer;
using static MusicHoarder.Api.Tests.Artists.ArtistTestKit;

namespace MusicHoarder.Api.Tests.Artists;

public class ArtistMonitorSweepPropertyTests
{
    private const string ArtistId = "27";
    private static readonly DateTime FollowedAt = new(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Days from the follow to each release: negative is the back catalog, positive is announced.</summary>
    private static readonly Gen<int[]> ReleaseOffsets =
        Gen.OneOf(Gen.Int[-9000, -1], Gen.Int[1, 60]).Array[1, 6];

    [Fact]
    [Trait("Regression", "40f3ae76")]
    public Task Every_release_announced_at_the_follow_is_queued_once_it_is_out_and_the_back_catalog_never_is() =>
        ReleaseOffsets.SampleAsync(async offsets =>
        {
            await using var db = NewContext();
            var deezer = new FakeDeezerCatalogService();
            deezer.ArtistReleases[ArtistId] = offsets.Select((days, i) =>
                Release($"r{i}", $"Record {(char)('a' + i)}", date: DateOnly.FromDateTime(FollowedAt.AddDays(days)).ToString("yyyy-MM-dd"))).ToList();
            for (var i = 0; i < offsets.Length; i++)
                deezer.Albums[$"r{i}"] = Album($"r{i}", $"Record {(char)('a' + i)}", "Daft Punk", $"Track {i}");
            var follow = new FollowedArtist
            {
                OwnerUserId = Owner,
                DeezerArtistId = ArtistId,
                Name = "Daft Punk",
                ArtistKey = "daft punk",
                AutoDownload = true,
                FollowedAtUtc = FollowedAt,
            };
            db.FollowedArtists.Add(follow);
            await db.SaveChangesAsync();
            var opts = EnricherOptions();
            var sweep = new ArtistMonitorSweep(
                db, deezer, Queuer(db, deezer, opts), new RecordingNotifier(),
                Microsoft.Extensions.Options.Options.Create(opts), NullLogger<ArtistMonitorSweep>.Instance);

            await sweep.CheckAsync(follow.Id, FollowedAt, default);
            var result = await sweep.CheckAsync(follow.Id, FollowedAt.AddDays(61), default);

            Assert.Equal(offsets.Count(days => days > 0), result.TracksQueued);
            Assert.Equal(offsets.Count(days => days < 0),
                await db.FollowedArtistReleases.IgnoreQueryFilters().CountAsync(r => r.Decision == FollowedReleaseDecision.Baseline));
        });
}
