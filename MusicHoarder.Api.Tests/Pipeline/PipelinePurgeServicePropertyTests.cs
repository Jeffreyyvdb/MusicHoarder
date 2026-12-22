using System.IO.Abstractions.TestingHelpers;
using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Pipeline;
using MusicHoarder.Api.Tests.Assets;

namespace MusicHoarder.Api.Tests.Pipeline;

public class PipelinePurgeServicePropertyTests
{
    private static readonly Guid Owner = WellKnownUsers.OwnerId;
    private static readonly Guid Other = Guid.Parse("7d1f9a40-1c0e-4b8e-9e55-2a51f0c3b7aa");

    // Who the ambient query filter thinks is asking: nobody (a background scope), the owner, or someone else.
    private static readonly Gen<Guid> Ambient = Gen.OneOf(Guid.Empty, Owner, Other);

    [Fact]
    [Trait("Regression", "#58")]
    public void A_purge_deletes_every_song_of_the_requesting_owner_and_nobody_elses()
    {
        Gen.Select(Gen.Int[0, 5], Gen.Int[0, 5], Ambient)
            .Sample((ownerSongs, otherSongs, ambient) =>
            {
                using var db = Context(ambient);
                Seed(db, ownerSongs, otherSongs);

                var result = Service(db).PurgeAllAsync(Guid.NewGuid(), Owner).GetAwaiter().GetResult();

                Assert.Equal(ownerSongs, result.SongsAffected);
                var left = db.Songs.IgnoreQueryFilters().Select(s => s.OwnerUserId).ToList();
                Assert.Equal(otherSongs, left.Count);
                Assert.All(left, id => Assert.Equal(Other, id));
            }, iter: 40);
    }

    [Fact]
    [Trait("Regression", "#58")]
    public void A_reset_rewinds_every_song_of_the_requesting_owner_and_nobody_elses()
    {
        Gen.Select(Gen.Int[0, 5], Gen.Int[0, 5], Ambient)
            .Sample((ownerSongs, otherSongs, ambient) =>
            {
                using var db = Context(ambient);
                Seed(db, ownerSongs, otherSongs);

                var result = Service(db).ResetPostFingerprintAsync(Guid.NewGuid(), Owner).GetAwaiter().GetResult();

                Assert.Equal(ownerSongs, result.SongsAffected);
                var rows = db.Songs.IgnoreQueryFilters().AsNoTracking().ToList();
                Assert.All(rows, s => Assert.Equal(
                    s.OwnerUserId == Owner ? EnrichmentStatus.Pending : EnrichmentStatus.Matched, s.EnrichmentStatus));
            }, iter: 40);
    }

    private static void Seed(MusicHoarderDbContext db, int ownerSongs, int otherSongs)
    {
        for (var i = 0; i < ownerSongs; i++)
            db.Songs.Add(Song(Owner, $"/source/owner-{i}.mp3"));
        for (var i = 0; i < otherSongs; i++)
            db.Songs.Add(Song(Other, $"/source/other-{i}.mp3"));
        db.SaveChanges();
    }

    private static SongMetadata Song(Guid owner, string path) => new()
    {
        OwnerUserId = owner,
        SourcePath = path,
        FileName = Path.GetFileName(path),
        Extension = ".mp3",
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
        Fingerprint = "fp",
        EnrichmentStatus = EnrichmentStatus.Matched,
    };

    private static MusicHoarderDbContext Context(Guid ambient) =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .Options,
            new FixedUser(ambient));

    private static readonly Microsoft.Extensions.Options.IOptions<MusicEnricherOptions> Options =
        Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
        });

    private static PipelinePurgeService Service(MusicHoarderDbContext db) =>
        new(
            db,
            Options,
            new LibraryDestinationCleaner(new MockFileSystem()),
            new JobManager(),
            new PurgeStatusTracker(),
            new StagedSourceReleaseTracker(),
            TestAudioAssets.Registry(Options),
            NullLogger<PipelinePurgeService>.Instance);

    private sealed class FixedUser(Guid id) : ICurrentUserAccessor
    {
        public CurrentUser? User => null;
        public Guid UserId => id;
    }
}
