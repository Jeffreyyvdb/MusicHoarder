using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using CsCheck;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Artwork;

namespace MusicHoarder.Api.Tests.Library;

public class LibraryBuilderServicePropertyTests
{
    private const int MaxAttempts = 5;

    [Fact]
    [Trait("Regression", "#331")]
    public void Every_track_the_build_query_offers_is_built_by_the_next_run()
    {
        Gen.Select(Gen.OneOf(EnrichmentStatus.Matched, EnrichmentStatus.NeedsReview).Array[1, 4], Gen.Bool)
            .Sample((statuses, buildNeedsReview) =>
            {
                var fileSystem = new MockFileSystem();
                using var db = CreateDb();
                for (var i = 0; i < statuses.Length; i++)
                    db.Songs.Add(Track(fileSystem, i, statuses[i], size: 5));
                db.SaveChanges();

                var offered = LibraryBuildQuery
                    .BuildCandidates(db.Songs.AsNoTracking(), null, MaxAttempts, buildNeedsReview)
                    .Select(s => s.Id)
                    .ToList();

                Builder(db, fileSystem, new CountingTagWriter(), buildNeedsReview).ProcessNextBatchAsync(Guid.NewGuid()).GetAwaiter().GetResult();

                var built = db.Songs.AsNoTracking().Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done).Select(s => s.Id).ToList();
                Assert.All(offered, id => Assert.Contains(id, built));
            }, iter: 40);
    }

    [Fact]
    [Trait("Regression", "#180")]
    public void A_re_tag_rewrites_every_requeued_file_even_when_its_size_did_not_change()
    {
        Gen.Int[1, 64].Array[1, 4].Sample(sizes =>
        {
            var fileSystem = new MockFileSystem();
            using var db = CreateDb();
            for (var i = 0; i < sizes.Length; i++)
                db.Songs.Add(Track(fileSystem, i, EnrichmentStatus.Matched, sizes[i]));
            db.SaveChanges();

            var tagWriter = new CountingTagWriter();
            var builder = Builder(db, fileSystem, tagWriter, buildNeedsReview: false);
            builder.ProcessNextBatchAsync(Guid.NewGuid()).GetAwaiter().GetResult();
            Assert.Equal(sizes.Length, tagWriter.Writes);

            foreach (var song in db.Songs)
                song.RequeueForRetag();
            db.SaveChanges();
            builder.ProcessNextBatchAsync(Guid.NewGuid()).GetAwaiter().GetResult();

            Assert.Equal(2 * sizes.Length, tagWriter.Writes);
        }, iter: 40);
    }

    private static SongMetadata Track(MockFileSystem fileSystem, int index, EnrichmentStatus status, int size)
    {
        var sourcePath = $"/source/{index}.mp3";
        fileSystem.AddFile(sourcePath, new MockFileData(new byte[size]));
        return new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            FileName = $"{index}.mp3",
            Extension = ".mp3",
            FileSizeBytes = size,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
            Artist = "Artist",
            AlbumArtist = "Artist",
            Album = "Album",
            Title = $"Track {index}",
            Year = 2026,
            TrackNumber = index + 1,
            EnrichmentStatus = status,
            LyricsStatus = LyricsStatus.Fetched,
        };
    }

    private static LibraryBuilderService Builder(
        MusicHoarderDbContext db, IFileSystem fileSystem, ILibraryTagWriter tagWriter, bool buildNeedsReview)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = "/source",
            DestinationDirectory = "/dest",
            LibraryBuilderBatchSize = 100,
            LibraryBuilderWorkerConcurrency = 1,
            EnableBuildNeedsReview = buildNeedsReview,
            MaxLibraryBuildAttempts = MaxAttempts,
            LyricsBeforeBuildWaitMinutes = 0,
        });
        var coverWriter = new AlbumCoverWriter(
            fileSystem,
            new CoverArtResolver(fileSystem, new NoPictureReader()),
            new StubExternalCoverArtFetcher(),
            new CoverResolutionCache(),
            new StubCoverThumbnailService(),
            options,
            NullLogger<AlbumCoverWriter>.Instance);

        return new LibraryBuilderService(
            new SingleScopeFactory(db, tagWriter),
            new DestinationPathResolver(options),
            fileSystem,
            new LibraryDestinationCleaner(fileSystem),
            tagWriter,
            coverWriter,
            new AlbumIdentityReconciler(),
            options,
            TestPipelineMetrics.Create(),
            new NoOpTrackSyncEnqueuer(),
            NullLogger<LibraryBuilderService>.Instance);
    }

    private static MusicHoarderDbContext CreateDb() => new(
        new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private sealed class CountingTagWriter : ILibraryTagWriter
    {
        private int _writes;

        public int Writes => _writes;

        public Task WriteTagsAsync(string path, SongMetadata song, AlbumIdentity albumIdentity, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _writes);
            return Task.CompletedTask;
        }
    }

    private sealed class NoPictureReader : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string filePath) => null;
    }

    private sealed class NoOpTrackSyncEnqueuer : MusicHoarder.Api.Sync.ITrackSyncEnqueuer
    {
        public void TryEnqueue(int songId, Guid ownerUserId) { }
    }

    private sealed class SingleScopeFactory(MusicHoarderDbContext db, ILibraryTagWriter tagWriter) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new SingleScope(new SingleScopeProvider(db, tagWriter));
    }

    private sealed class SingleScope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = provider;

        public void Dispose()
        {
        }
    }

    private sealed class SingleScopeProvider(MusicHoarderDbContext db, ILibraryTagWriter tagWriter) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(MusicHoarderDbContext)) return db;
            if (serviceType == typeof(ILibraryTagWriter)) return tagWriter;
            return null;
        }
    }
}
