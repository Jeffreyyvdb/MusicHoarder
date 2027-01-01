using CsCheck;
using Microsoft.Extensions.Logging;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Persistence;
using static MusicHoarder.Api.Tests.Download.AutomaticUpgradeSweepTests;

namespace MusicHoarder.Api.Tests.Download;

public class AutomaticUpgradeSweepPropertyTests
{
    private static readonly Gen<string?> MaybeId = Gen.OneOf<string?>(null, "", "   ", "sp-1", "USRC17607839");

    private static readonly Gen<(bool Unreleased, string? SpotifyId, string? Isrc)> Identity =
        Gen.Select(Gen.Bool, MaybeId, MaybeId);

    [Fact]
    [Trait("Regression", "#796")]
    public void With_only_streaming_catalog_providers_active_the_sweep_queues_only_released_songs_with_an_id()
    {
        Gen.Select(Identity.Array[1, 10], Gen.Bool, Gen.Bool)
            .Sample((identities, unconfiguredSlskd, ytDlpFirst) =>
            {
                using var db = NewContext();
                db.Songs.AddRange(identities.Select((identity, i) => SongWith(i + 1, identity)));
                db.SaveChanges();

                IUpgradeProvider[] providers = unconfiguredSlskd
                    ? [new FakeUpgradeProvider("spotiflac", true, true), new FakeUpgradeProvider("slskd", false, false)]
                    : [new FakeUpgradeProvider("spotiflac", true, true)];
                var registered = providers.Select(p => p.Name).ToArray();
                string[] chain = ytDlpFirst ? ["yt-dlp", .. registered] : [.. registered, "yt-dlp"];
                var logger = new RecordingLogger<AutomaticUpgradeSweep>();
                CreateSweep(db, new QualityUpgradeChannel(), chain, providers, [new FakeDownloadOnlyProvider("yt-dlp")], logger: logger)
                    .SweepAsync(default).GetAwaiter().GetResult();

                var expected = identities
                    .Select((identity, i) => (identity, Id: i + 1))
                    .Where(s => !s.identity.Unreleased
                        && (!string.IsNullOrWhiteSpace(s.identity.SpotifyId) || !string.IsNullOrWhiteSpace(s.identity.Isrc)))
                    .Select(s => s.Id);
                Assert.Equal(expected.Order(), db.UpgradeRequests.Select(r => r.SongId).ToList().Order());
                Assert.DoesNotContain(logger.Messages, m => m.Level == LogLevel.Warning);
            });
    }

    [Fact]
    [Trait("Regression", "#796")]
    public void With_a_search_provider_active_beside_spotiflac_every_lossy_song_is_queued()
    {
        Identity.Array[1, 10].Sample(identities =>
        {
            using var db = NewContext();
            db.Songs.AddRange(identities.Select((identity, i) => SongWith(i + 1, identity)));
            db.SaveChanges();

            CreateSweep(db, new QualityUpgradeChannel(), ["spotiflac", "slskd", "yt-dlp"],
                    [new FakeUpgradeProvider("spotiflac", true, true), new FakeUpgradeProvider("slskd", true, false)],
                    [new FakeDownloadOnlyProvider("yt-dlp")])
                .SweepAsync(default).GetAwaiter().GetResult();

            Assert.Equal(identities.Length, db.UpgradeRequests.Count());
        });
    }

    private static SongMetadata SongWith(int id, (bool Unreleased, string? SpotifyId, string? Isrc) identity) =>
        Song(id, ".opus", spotifyId: identity.SpotifyId, isrc: identity.Isrc, isUnreleased: identity.Unreleased);
}
