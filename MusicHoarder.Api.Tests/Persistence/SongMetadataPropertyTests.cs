using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

public class SongMetadataPropertyTests
{
    private static readonly DateTime Epoch = new(2018, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Gen<DateTime> Moment = Gen.Int[0, 3000].Select(days => Epoch.AddDays(days));

    [Fact]
    [Trait("Regression", "#453")]
    public void A_source_upgrade_never_moves_when_a_track_was_acquired()
    {
        Gen.Select(Moment, Moment, Moment.Nullable(), Moment).Sample((lastModified, indexed, acquired, upgradedFileModified) =>
        {
            var song = new SongMetadata
            {
                OwnerUserId = WellKnownUsers.OwnerId,
                SourcePath = "/source/a.opus",
                FileName = "a.opus",
                Extension = ".opus",
                FileSizeBytes = 1,
                LastModifiedUtc = lastModified,
                IndexedAtUtc = indexed,
                AcquiredAtUtc = acquired,
            };
            var acquiredBefore = song.AcquiredAtUtc ?? SongMetadata.SeedAcquiredAt(song.LastModifiedUtc, song.IndexedAtUtc);

            song.ApplySourceUpgrade("/downloads/a.flac", 2, "a.flac", ".flac", upgradedFileModified, 1000, null, null, null);

            Assert.Equal(acquiredBefore, song.AcquiredAtUtc ?? SongMetadata.SeedAcquiredAt(song.LastModifiedUtc, song.IndexedAtUtc));
        });
    }
}
