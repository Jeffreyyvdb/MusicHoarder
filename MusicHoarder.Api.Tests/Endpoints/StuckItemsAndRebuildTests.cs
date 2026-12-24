using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;

namespace MusicHoarder.Api.Tests.Endpoints;

public class StuckItemsAndRebuildTests
{
    [Fact]
    public async Task GetStuckItems_returns_failed_enrichment_and_quarantined_builds()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { MaxLibraryBuildAttempts = 3 });

        await using (var seed = CreateDb(dbName))
        {
            var failed = NewSong("Failed Song", "Artist A", EnrichmentStatus.Failed);
            failed.EnrichmentError = "MusicBrainz rate limit exceeded (503)";

            var quarantined = NewSong("Quarantined Song", "Artist B", EnrichmentStatus.Matched);
            quarantined.LibraryBuildStatus = LibraryBuildStatus.Failed;
            quarantined.LibraryBuildError = "TagLib#: corrupt ID3 frame";
            quarantined.LibraryBuildAttempts = 3;

            var healthy = NewSong("Healthy Song", "Artist C", EnrichmentStatus.Matched);
            healthy.LibraryBuildStatus = LibraryBuildStatus.Done;

            seed.Songs.AddRange(failed, quarantined, healthy);
            await seed.SaveChangesAsync();
        }

        await using var db = CreateDb(dbName);
        var result = await EnrichmentEndpoints.GetStuckItems(db, opts, CancellationToken.None);
        var ok = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<StuckItemsResponse>>(result);
        var payload = ok.Value!;

        var failedRow = Assert.Single(payload.FailedEnrichment);
        Assert.Equal("Failed Song", failedRow.Title);
        Assert.Equal("Artist A", failedRow.Artist);
        Assert.Equal("MusicBrainz rate limit exceeded (503)", failedRow.EnrichmentError);

        var quarantinedRow = Assert.Single(payload.Quarantined);
        Assert.Equal("Quarantined Song", quarantinedRow.Title);
        Assert.Equal("Artist B", quarantinedRow.Artist);
        Assert.Equal("TagLib#: corrupt ID3 frame", quarantinedRow.LibraryBuildError);
        Assert.Equal(3, quarantinedRow.LibraryBuildAttempts);
    }

    [Fact]
    public async Task RebuildQuarantined_resets_selected_or_all_and_starts_build_job()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var opts = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { MaxLibraryBuildAttempts = 3 });
        var availability = new AlwaysAvailableDirectories();
        int q1Id, q2Id, healthyId;

        await using (var seed = CreateDb(dbName))
        {
            var q1 = NewSong("Q1", "Artist 1", EnrichmentStatus.Matched);
            q1.LibraryBuildStatus = LibraryBuildStatus.Failed;
            q1.LibraryBuildError = "disk full";
            q1.LibraryBuildAttempts = 3;

            var q2 = NewSong("Q2", "Artist 2", EnrichmentStatus.Matched);
            q2.LibraryBuildStatus = LibraryBuildStatus.Failed;
            q2.LibraryBuildError = "permission denied";
            q2.LibraryBuildAttempts = 4;

            var healthy = NewSong("Healthy", "Artist 3", EnrichmentStatus.Matched);
            healthy.LibraryBuildStatus = LibraryBuildStatus.Done;

            seed.Songs.AddRange(q1, q2, healthy);
            await seed.SaveChangesAsync();
            q1Id = q1.Id;
            q2Id = q2.Id;
            healthyId = healthy.Id;
        }

        // First: rebuild only q1
        var jobs1 = new JobManager();
        await using (var db = CreateDb(dbName))
        {
            var result = await EnrichmentEndpoints.RebuildQuarantined(
                new RebuildQuarantinedRequest([q1Id]),
                db,
                availability,
                jobs1,
                opts,
                CancellationToken.None);
            Assert.NotNull(result);
        }

        await using (var verify = CreateDb(dbName))
        {
            var s1 = await verify.Songs.FirstAsync(s => s.Id == q1Id);
            var s2 = await verify.Songs.FirstAsync(s => s.Id == q2Id);
            var s3 = await verify.Songs.FirstAsync(s => s.Id == healthyId);
            Assert.Equal(LibraryBuildStatus.Pending, s1.LibraryBuildStatus);
            Assert.Equal(0, s1.LibraryBuildAttempts);
            Assert.Null(s1.LibraryBuildError);
            Assert.Equal(LibraryBuildStatus.Failed, s2.LibraryBuildStatus);
            Assert.Equal(LibraryBuildStatus.Done, s3.LibraryBuildStatus);
        }

        Assert.Equal("Running", jobs1.GetStepSnapshot(JobType.Build).Status);

        // Second: rebuild all remaining quarantined (q2)
        var jobs2 = new JobManager();
        await using (var db = CreateDb(dbName))
        {
            var result = await EnrichmentEndpoints.RebuildQuarantined(
                request: null,
                db,
                availability,
                jobs2,
                opts,
                CancellationToken.None);
            Assert.NotNull(result);
        }

        await using (var verify = CreateDb(dbName))
        {
            var s2 = await verify.Songs.FirstAsync(s => s.Id == q2Id);
            Assert.Equal(LibraryBuildStatus.Pending, s2.LibraryBuildStatus);
            Assert.Equal(0, s2.LibraryBuildAttempts);
            Assert.Null(s2.LibraryBuildError);
        }

        Assert.Equal("Running", jobs2.GetStepSnapshot(JobType.Build).Status);
    }

    private static MusicHoarderDbContext CreateDb(string name)
    {
        var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new MusicHoarderDbContext(opts);
    }

    private static SongMetadata NewSong(string title, string artist, EnrichmentStatus status) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = $"/source/{Guid.NewGuid():N}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1024,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Title = title,
        Artist = artist,
        EnrichmentStatus = status,
        LibraryBuildStatus = LibraryBuildStatus.Pending,
    };

    private sealed class AlwaysAvailableDirectories : IDirectoryAvailability
    {
        public DirectoryAvailabilitySnapshot Current => new(true, true, "/src", "/dest", DateTime.UtcNow);
        public Task<DirectoryAvailabilitySnapshot> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    }
}
