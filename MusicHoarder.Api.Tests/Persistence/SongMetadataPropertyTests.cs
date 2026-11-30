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

    private static readonly Gen<string> Words =
        Gen.String[Gen.Char['a', 'z'], 3, 8].Array[1, 6].Select(words => string.Join(' ', words));

    [Fact]
    [Trait("Regression", "#752")]
    public void Lrclib_plain_text_replaces_genius_plain_text_and_never_the_other_way_round()
    {
        Gen.Select(Gen.Enum<LyricsOrigin>(), Words, Gen.Enum<LyricsOrigin>(), Words, Gen.Int[1, 99].Nullable())
            .Where((_, held, _, offered, _) => held != offered)
            .Sample((heldOrigin, held, offeredOrigin, offered, lrclibId) =>
            {
                var song = new SongMetadata
                {
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/source/a.flac",
                    FileName = "a.flac",
                    Extension = ".flac",
                    FileSizeBytes = 1,
                    LastModifiedUtc = Epoch,
                    IndexedAtUtc = Epoch,
                };
                song.ApplyLyricsResult(null, held, false, origin: heldOrigin, geniusSongId: heldOrigin == LyricsOrigin.Genius ? 7 : null);

                song.TryApplyLyricsUpgrade(null, offered, false, lrclibId, origin: offeredOrigin,
                    geniusSongId: offeredOrigin == LyricsOrigin.Genius ? 8 : null);

                if (heldOrigin == LyricsOrigin.Genius && offeredOrigin == LyricsOrigin.Lrclib)
                    Assert.Equal(offered, song.PlainLyrics);
                if (heldOrigin == LyricsOrigin.Lrclib && offeredOrigin == LyricsOrigin.Genius)
                    Assert.Equal(held, song.PlainLyrics);
            });
    }
}
