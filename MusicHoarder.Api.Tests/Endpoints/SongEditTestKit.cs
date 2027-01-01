using System.IO.Abstractions.TestingHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>What the album edit and track edit tests share.</summary>
internal static class SongEditTestKit
{
    internal static SongMetadata MakeSong(
        string sourcePath,
        string fileName,
        string? destinationPath = null,
        EnrichmentStatus status = EnrichmentStatus.Matched,
        LibraryBuildStatus buildStatus = LibraryBuildStatus.Pending)
    {
        var now = DateTime.UtcNow;
        return new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            FileName = fileName,
            Extension = ".flac",
            FileSizeBytes = 1024,
            LastModifiedUtc = now,
            IndexedAtUtc = now,
            EnrichmentStatus = status,
            LibraryBuildStatus = buildStatus,
        };
    }

    internal static MusicHoarderDbContext CreateDbContext(
        bool withRebuildInterceptor = false,
        CurrentUser? ownerFilterUser = null)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"song-edit-{Guid.NewGuid():N}");

        if (withRebuildInterceptor)
        {
            var opts = new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                AutoStartPipeline = true,
            });
            builder.AddInterceptors(new RebuildOnMetadataChangeInterceptor(opts));
        }

        return new MusicHoarderDbContext(
            builder.Options,
            new TestCurrentUserAccessor(ownerFilterUser ?? TestCurrentUserAccessor.OwnerUser));
    }

    internal static AlbumCoverWriter CreateCoverWriter(
        MockFileSystem fs,
        ICoverResolutionCache? cache = null,
        ICoverThumbnailService? thumbs = null)
    {
        var resolver = new CoverArtResolver(fs, new FixedEmbeddedPictureReader());
        return new AlbumCoverWriter(
            fs,
            resolver,
            new StubExternalCoverArtFetcher(),
            cache ?? new RecordingCoverResolutionCache(),
            thumbs ?? new StubCoverThumbnailService(),
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions()),
            NullLogger<AlbumCoverWriter>.Instance);
    }

    internal sealed class RecordingCoverResolutionCache : ICoverResolutionCache
    {
        public List<string> InvalidatedPaths { get; } = [];
        public bool TryGet(int songId, out CoverResolutionEntry? entry) { entry = null; return false; }
        public void Store(int songId, CoverResolutionEntry entry) { }
        public void NoteStat(int songId, DateTime nowUtc) { }
        public bool RestatDue(CoverResolutionEntry entry, DateTime nowUtc) => false;
        public void Invalidate(int songId) { }
        public void InvalidatePath(string directoryOrFilePath) => InvalidatedPaths.Add(directoryOrFilePath);
    }
}
