using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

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
                using var db = Db();
                db.Songs.AddRange(identities.Select((identity, i) => Song(i + 1, identity)));
                db.SaveChanges();

                IUpgradeProvider[] providers = unconfiguredSlskd
                    ? [new Provider("spotiflac", true, true), new Provider("slskd", false, false)]
                    : [new Provider("spotiflac", true, true)];
                var registered = providers.Select(p => p.Name).ToArray();
                string[] chain = ytDlpFirst ? ["yt-dlp", .. registered] : [.. registered, "yt-dlp"];
                var logger = new RecordingLogger<AutomaticUpgradeSweep>();
                Sweep(db, chain, providers, logger).SweepAsync(default).GetAwaiter().GetResult();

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
            using var db = Db();
            db.Songs.AddRange(identities.Select((identity, i) => Song(i + 1, identity)));
            db.SaveChanges();

            Sweep(db, ["spotiflac", "slskd", "yt-dlp"],
                    [new Provider("spotiflac", true, true), new Provider("slskd", true, false)],
                    new RecordingLogger<AutomaticUpgradeSweep>())
                .SweepAsync(default).GetAwaiter().GetResult();

            Assert.Equal(identities.Length, db.UpgradeRequests.Count());
        });
    }

    private static AutomaticUpgradeSweep Sweep(
        MusicHoarderDbContext db, string[] chain, IUpgradeProvider[] providers, ILogger<AutomaticUpgradeSweep> logger) =>
        new(
            db, providers, [new FakeDownloadOnlyProvider("yt-dlp")], new QualityUpgradeChannel(), new OwnerLookupService(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/src",
                DestinationDirectory = "/dest",
                DownloadProviders = chain,
                EnableAutomaticQualityUpgrades = true,
                QualityUpgradeCooldownDays = 30,
                QualityUpgradeDeferredRetryHours = 6,
                QualityUpgradeBatchSize = 50,
            }),
            logger);

    private static MusicHoarderDbContext Db() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static SongMetadata Song(int id, (bool Unreleased, string? SpotifyId, string? Isrc) identity) => new()
    {
        Id = id,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/src/{id}.opus",
        FileSizeBytes = 1000,
        FileName = $"{id}.opus",
        Extension = ".opus",
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        LibraryBuildStatus = LibraryBuildStatus.Done,
        IsUnreleased = identity.Unreleased,
        SpotifyId = identity.SpotifyId,
        Isrc = identity.Isrc,
        Artist = "Artist",
        Title = "Song",
    };

    private sealed class Provider(string name, bool configured, bool requiresStreamingIdentity) : IUpgradeProvider
    {
        public string Name => name;
        public bool RequiresStreamingIdentity => requiresStreamingIdentity;
        public bool CanUpgrade(UpgradeFloor floor) => configured && floor.Tier < AudioCodecTier.Lossless;
        public Task<DownloadResult> DownloadBetterAsync(DownloadRequest req, UpgradeFloor floor, CancellationToken ct) =>
            Task.FromResult(DownloadResult.Missing("test"));
    }
}
