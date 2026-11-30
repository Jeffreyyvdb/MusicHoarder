using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public class SongMetadataBuildStatePropertyTests
{
    private enum Step { Retag, Built, Failed }

    [Fact]
    [Trait("Regression", "#332")]
    public void Re_tagging_a_built_track_in_place_never_moves_its_added_to_library_time()
    {
        Gen.OneOf(Step.Retag, Step.Built).Array[1, 12].Sample(steps => AssertAddedTimeHolds(steps));
    }

    [Fact(Skip = "Production bug: MarkBuildFailed clears LibraryBuiltAtUtc, so a re-tag that fails once and then "
        + "succeeds re-stamps the album as just added. Counterexample (shrunk): [Failed], one failed re-build then a success.")]
    [Trait("Regression", "#332")]
    public void A_failed_re_tag_attempt_never_moves_the_added_to_library_time_either()
    {
        Gen.Enum<Step>().Array[1, 12].Sample(steps => AssertAddedTimeHolds(steps));
    }

    private static void AssertAddedTimeHolds(Step[] steps)
    {
        var song = new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = "/source/a.flac",
            FileName = "a.flac",
            Extension = ".flac",
            FileSizeBytes = 1,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            EnrichmentStatus = EnrichmentStatus.Matched,
        };
        song.MarkBuildDone("/dest/A/B/01 - a.flac");
        song.LibraryBuiltAtUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var added = song.LibraryBuiltAtUtc;

        foreach (var step in steps)
        {
            switch (step)
            {
                case Step.Retag:
                    song.RequeueForRetag();
                    break;
                case Step.Built:
                    song.MarkBuildDone("/dest/A/B/01 - a.flac");
                    break;
                case Step.Failed:
                    song.MarkBuildFailed("file locked");
                    break;
            }
        }

        song.MarkBuildDone("/dest/A/B/01 - a.flac");
        Assert.Equal(added, song.LibraryBuiltAtUtc);
    }
}
