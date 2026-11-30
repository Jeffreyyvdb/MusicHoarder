using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Snapshots;

namespace MusicHoarder.Api.Tests.Snapshots;

public class EnrichmentSnapshotServicePropertyTests
{
    private static readonly Gen<string> Core =
        Gen.Select(Gen.Int[0, 40], Gen.Int[0, 40], Gen.Int[0, 40], (major, minor, patch) => $"{major}.{minor}.{patch}");

    private static readonly Gen<string> BuildMetadata =
        Gen.String[Gen.OneOf(Gen.Char['a', 'z'], Gen.Char['0', '9'], Gen.Const('.')), 1, 40];

    private static readonly Gen<string> Padding = Gen.String[Gen.Char[' ', ' '], 0, 3];

    [Fact]
    [Trait("Regression", "#144")]
    public void A_resolved_version_is_the_bare_semver_without_build_metadata()
    {
        Gen.Select(Padding, Core, BuildMetadata, Padding)
            .Sample((lead, core, build, trail) =>
                Assert.Equal(core, EnrichmentSnapshotService.ResolveVersion($"{lead}{core}+{build}{trail}")));
    }

    private enum Step { AddSong, ToggleDeezer, Capture }

    [Fact]
    [Trait("Regression", "#162")]
    public void The_timeline_holds_one_point_per_configuration_however_often_it_is_captured()
    {
        Gen.Select(Gen.Enum<Step>(), Gen.OneOf(EnrichmentStatus.Matched, EnrichmentStatus.NeedsReview, EnrichmentStatus.Failed))
            .Array[1, 25]
            .Sample(steps =>
            {
                using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                    .Options);
                var enricher = new MusicEnricherOptions();
                var service = new EnrichmentSnapshotService(
                    db, new Monitor<MusicEnricherOptions>(enricher), new Monitor<QualityGradingOptions>(new QualityGradingOptions()),
                    NullLogger<EnrichmentSnapshotService>.Instance);
                var capturedConfigs = new HashSet<bool>();

                foreach (var (step, status) in steps)
                {
                    switch (step)
                    {
                        case Step.AddSong:
                            db.Songs.Add(Song(db.Songs.IgnoreQueryFilters().Count() + 1, status));
                            db.SaveChanges();
                            break;
                        case Step.ToggleDeezer:
                            enricher.EnableDeezerProvider = !enricher.EnableDeezerProvider;
                            break;
                        case Step.Capture:
                            service.CaptureAsync(WellKnownUsers.OwnerId, SnapshotTrigger.PipelineRun, null).GetAwaiter().GetResult();
                            capturedConfigs.Add(enricher.EnableDeezerProvider);
                            Assert.Equal(capturedConfigs.Count, db.EnrichmentSnapshots.IgnoreQueryFilters().Count());
                            break;
                    }
                }
            });
    }

    private static SongMetadata Song(int n, EnrichmentStatus status) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/music/song-{n}.mp3",
        FileName = $"song-{n}.mp3",
        Extension = ".mp3",
        FileSizeBytes = 1_000_000,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = $"Title {n}",
        Artist = "Artist",
        EnrichmentStatus = status,
    };

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [Fact]
    [Trait("Regression", "f53c9e9a")]
    public Task A_snapshot_refreshed_in_place_from_a_background_scope_holds_one_row_per_song() =>
        Gen.Select(Gen.Int[1, 6], Gen.Double[0, 1].Array[1, 5]).SampleAsync(async (songCount, refreshes) =>
        {
            // A hosted service's context: a request-less current-user accessor, so the tenancy filters are on.
            await using var db = new MusicHoarderDbContext(
                new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
                new HttpContextCurrentUserAccessor(new Microsoft.AspNetCore.Http.HttpContextAccessor()));
            var songs = Enumerable.Range(0, songCount)
                .Select(_ => EnrichmentSnapshotServiceTests.AddSong(db, EnrichmentStatus.NeedsReview, confidence: 0.4))
                .ToList();
            await db.SaveChangesAsync();
            var service = EnrichmentSnapshotServiceTests.CreateService(db);
            await service.CaptureAsync(WellKnownUsers.OwnerId, SnapshotTrigger.PipelineRun, null);

            foreach (var confidence in refreshes)
            {
                songs[(int)(confidence * (songCount - 1))].MatchConfidence = confidence;
                await db.SaveChangesAsync();
                await service.CaptureAsync(WellKnownUsers.OwnerId, SnapshotTrigger.PipelineRun, null);

                var rows = await db.EnrichmentSnapshotSongs.IgnoreQueryFilters().Select(s => s.SongId).ToListAsync();
                Assert.Equal(songs.Select(s => s.Id).Order(), rows.Order());
            }
        });
}
