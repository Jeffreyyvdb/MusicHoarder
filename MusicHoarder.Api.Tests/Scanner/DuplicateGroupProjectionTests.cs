using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Tests.Scanner;

/// <summary>The duplicates read model in isolation: plain link rows and a song dictionary in, a report out.</summary>
public class DuplicateGroupProjectionTests
{
    [Fact]
    public void Build_PinnedMember_IsKeeperAndPinned_BuiltIsDoneWithADestination()
    {
        var pinned = Song(1, ".mp3", bitrate: 128);
        pinned.DuplicateKeeperPinnedAtUtc = DateTime.UtcNow;
        var built = Song(2, ".flac");
        built.LibraryBuildStatus = LibraryBuildStatus.Done;
        built.DestinationPath = "/dest/2.flac";
        var doneWithoutPath = Song(3, ".flac");
        doneWithoutPath.LibraryBuildStatus = LibraryBuildStatus.Done;
        var links = new[]
        {
            Link(1, 2, DuplicateMatchReason.ExactFingerprint, DuplicateConfidence.Confirmed),
            Link(2, 3, DuplicateMatchReason.ExactFingerprint, DuplicateConfidence.Confirmed),
        };

        var byId = Assert.Single(DuplicateGroupProjection.Build(links, ById(pinned, built, doneWithoutPath)).DuplicateGroups)
            .Members.ToDictionary(m => m.Id);

        Assert.True(byId[1].IsKeeper);
        Assert.True(byId[1].IsPinned);
        Assert.False(byId[1].IsBuilt);
        Assert.False(byId[2].IsKeeper);
        Assert.True(byId[2].IsBuilt);
        Assert.False(byId[3].IsBuilt);
    }

    [Theory]
    [InlineData(DuplicateMatchReason.None, new string[0])]
    [InlineData(DuplicateMatchReason.ExactFingerprint, new[] { "exact-fingerprint" })]
    [InlineData(DuplicateMatchReason.FingerprintSimilarity, new[] { "fingerprint-similarity" })]
    [InlineData(DuplicateMatchReason.AcoustIdTrack, new[] { "acoustid" })]
    [InlineData(DuplicateMatchReason.Isrc, new[] { "isrc" })]
    [InlineData(DuplicateMatchReason.Metadata, new[] { "metadata" })]
    [InlineData(DuplicateMatchReason.Metadata | DuplicateMatchReason.ExactFingerprint | DuplicateMatchReason.Isrc,
        new[] { "exact-fingerprint", "isrc", "metadata" })]
    public void DescribeReasons_NamesEachFlag_InFlagOrder(DuplicateMatchReason reasons, string[] expected)
    {
        Assert.Equal(expected, DuplicateGroupProjection.DescribeReasons(reasons));
    }

    // --- helpers ---------------------------------------------------------------------------------

    private static Dictionary<int, SongMetadata> ById(params SongMetadata[] songs) => songs.ToDictionary(s => s.Id);

    private static SongMetadata Song(int id, string extension, int? bitrate = null, long size = 20_000_000) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/src/{id}{extension}",
        FileName = $"{id}{extension}",
        Extension = extension,
        FileSizeBytes = size,
        Bitrate = bitrate,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    private static SongDuplicateLink Link(
        int low, int high,
        DuplicateMatchReason reasons,
        DuplicateConfidence confidence) => new()
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SongIdLow = low,
            SongIdHigh = high,
            Reasons = reasons,
            Confidence = confidence,
            Status = DuplicateLinkStatus.Active,
            DetectedAtUtc = DateTime.UtcNow,
        };
}
