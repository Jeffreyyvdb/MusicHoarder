using CsCheck;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Download;

public class MusicVideoCandidateCachePropertyTests
{
    private const string Attached = "vid-attached";

    private static readonly DateTime Now = new(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>How many fresh candidates one search finds; 0 is a search that found nothing new.</summary>
    private static readonly Gen<int[]> Searches = Gen.Int[0, 3].Array[1, 6];

    [Fact]
    [Trait("Regression", "3b93d39f")]
    [Trait("Regression", "1889582d")]
    public Task Only_a_search_that_found_a_video_besides_the_attached_one_is_ever_served() =>
        Gen.Select(Gen.Bool, Searches).SampleAsync(async (hasAttached, searches) =>
        {
            var attached = hasAttached ? Attached : null;
            await using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
            var song = Song();
            db.Songs.Add(song);
            await db.SaveChangesAsync();

            var downloader = new FakeMusicVideoDownloader();
            var cache = new MusicVideoCandidateCache(
                downloader, new NoProbe(),
                Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/s", DestinationDirectory = "/d" }),
                new FixedClock(), new MusicVideoOutcomeMemo(), NullLogger<MusicVideoCandidateCache>.Instance);

            int? lastFound = null;
            for (var i = 0; i < searches.Length; i++)
            {
                var fresh = searches[i];
                var round = i;
                downloader.OnSuggest = request =>
                [
                    .. request.PinnedIdOrUrl is { } pinned ? [Candidate(pinned)] : Array.Empty<MusicVideoCandidate>(),
                    .. Enumerable.Range(0, fresh).Select(n => Candidate($"vid-{round}-{n}")),
                ];

                var list = await cache.SearchAsync(db, song, attached, probeTop: false, default);
                if (fresh > 0)
                    lastFound = fresh + (attached is null ? 0 : 1);
                else
                    Assert.Empty(list.Candidates);

                Assert.Equal(lastFound, (await cache.GetAsync(db, song, default))?.Candidates.Count);
            }
        });

    private static MusicVideoCandidate Candidate(string id) => new(id, "Song (Official Video)", "Artist", 200, 50, null);

    private static SongMetadata Song() => new()
    {
        Id = 1,
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = "/src/1.opus",
        FileName = "1.opus",
        Extension = ".opus",
        FileSizeBytes = 1,
        LastModifiedUtc = Now,
        IndexedAtUtc = Now,
        AcquiredAtUtc = Now.AddDays(-1),
        EnrichmentStatus = EnrichmentStatus.Matched,
        Artist = "Artist",
        Title = "Title",
        DurationSeconds = 200,
    };

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class NoProbe : IMusicVideoProbe
    {
        public Task<MusicVideoProbeResult> ProbeAsync(string videoIdOrUrl, CancellationToken ct) =>
            throw new InvalidOperationException("the search is run without probing");
    }

    [Fact]
    [Trait("Regression", "#727")]
    public void However_often_a_search_fails_from_a_background_scope_the_song_keeps_one_candidate_set()
    {
        Gen.Bool.Array[1, 6].Sample(inBackground =>
        {
            var dbOptions = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
            using (var seed = new MusicHoarderDbContext(dbOptions))
            {
                seed.Users.Add(new User { Id = WellKnownUsers.OwnerId, Email = "a@example.com", EmailNormalized = "A@EXAMPLE.COM", Role = UserRole.Admin });
                seed.Songs.Add(new SongMetadata
                {
                    Id = 1,
                    OwnerUserId = WellKnownUsers.OwnerId,
                    SourcePath = "/src/1.opus",
                    FileName = "1.opus",
                    Extension = ".opus",
                    FileSizeBytes = 1,
                    LastModifiedUtc = Now,
                    IndexedAtUtc = Now,
                    Artist = "Artist",
                    Title = "Title",
                    DurationSeconds = 200,
                });
                seed.SaveChanges();
            }

            var cache = new MusicVideoCandidateCache(
                null!, null!, Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions { SourceDirectory = "/src", DestinationDirectory = "/dst" }),
                TimeProvider.System, new MusicVideoOutcomeMemo(), NullLogger<MusicVideoCandidateCache>.Instance);
            foreach (var background in inBackground)
            {
                using var db = background
                    ? new MusicHoarderDbContext(dbOptions, new HttpContextCurrentUserAccessor(new HttpContextAccessor()))
                    : new MusicHoarderDbContext(dbOptions);
                var song = db.Songs.IgnoreQueryFilters().AsNoTracking().Single();
                cache.RecordFailureAsync(db, song, "YouTube said no", default).GetAwaiter().GetResult();
            }

            using var check = new MusicHoarderDbContext(dbOptions);
            Assert.Single(check.SongVideoCandidateSets.IgnoreQueryFilters().ToList());
        });
    }
}
