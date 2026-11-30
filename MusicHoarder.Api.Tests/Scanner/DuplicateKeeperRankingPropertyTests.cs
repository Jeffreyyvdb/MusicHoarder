using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Scanner;

public class DuplicateKeeperRankingPropertyTests
{
    private static readonly Gen<SongMetadata> Copy = Gen.Select(
        Gen.OneOf(EnrichmentStatus.Matched, EnrichmentStatus.NeedsReview, EnrichmentStatus.Pending, EnrichmentStatus.Failed),
        Gen.Bool,
        Gen.Long[1_000, 9_000_000],
        (status, built, size) =>
        {
            var song = new SongMetadata
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SourcePath = $"/source/{size}.mp3",
                FileName = $"{size}.mp3",
                Extension = ".mp3",
                Bitrate = 320,
                FileSizeBytes = size,
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                EnrichmentStatus = status,
            };
            if (built)
                song.MarkBuildDone($"/dest/{size}.mp3");
            return song;
        });

    private static readonly Gen<List<SongMetadata>> Cluster = Copy.Array[2, 6].Select(copies =>
    {
        for (var i = 0; i < copies.Length; i++)
            copies[i].Id = i + 1;
        return copies.ToList();
    });

    [Fact]
    [Trait("Regression", "#291")]
    public void Among_equal_quality_copies_a_matched_copy_is_always_kept_over_an_unmatched_one()
    {
        Cluster.Sample(cluster =>
        {
            var keeper = IDuplicateDetectionService.RankKeeperFirst(cluster)[0];
            if (cluster.Any(s => s.EnrichmentStatus == EnrichmentStatus.Matched))
                Assert.Equal(EnrichmentStatus.Matched, keeper.EnrichmentStatus);
        });
    }

    [Fact]
    [Trait("Regression", "#291")]
    public void Among_equally_trusted_copies_the_built_one_is_always_kept()
    {
        Cluster.Sample(cluster =>
        {
            var keeper = IDuplicateDetectionService.RankKeeperFirst(cluster)[0];
            var keeperMatched = keeper.EnrichmentStatus == EnrichmentStatus.Matched;
            var peers = cluster.Where(s => (s.EnrichmentStatus == EnrichmentStatus.Matched) == keeperMatched);
            if (peers.Any(s => s.IsBuilt))
                Assert.True(keeper.IsBuilt);
        });
    }
}
