using System.IO.Abstractions.TestingHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Persistence.Interceptors;
using MusicHoarder.Api.Tests.Artwork;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Endpoints;

public class TrackEditEndpointsTests
{
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static readonly byte[] WebpBytes =
    [
        (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00,
        (byte)'W', (byte)'E', (byte)'B', (byte)'P', (byte)'V', (byte)'P', (byte)'8', (byte)' ',
    ];

    [Theory]
    [InlineData(EnrichmentStatus.Matched)]
    [InlineData(EnrichmentStatus.NeedsReview)]
    [InlineData(EnrichmentStatus.Failed)]
    public async Task PatchMetadata_updates_all_fields_locks_approval_and_resets_built_song(EnrichmentStatus status)
    {
        await using var db = CreateDbContext(withRebuildInterceptor: true);
        var song = MakeSong(
            sourcePath: "/source/midnight.flac",
            destinationPath: "/dest/M83/Old Album/02 Midnight City.flac",
            fileName: "02 Midnight City.flac",
            status: status,
            buildStatus: LibraryBuildStatus.Done);
        song.Title = "Old Title";
        song.Artist = "Old Artist";
        song.AlbumArtist = "Old Album Artist";
        song.Album = "Old Album";
        song.Year = 2010;
        song.TrackNumber = 1;
        song.DiscNumber = 1;
        song.Genre = "Electronic";
        song.LibraryBuiltAtUtc = DateTime.UtcNow.AddDays(-1);
        song.IsManuallyApproved = false;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var request = new UpdateSongMetadataRequest(
            Title: "Midnight City",
            Artist: "M83",
            AlbumArtist: "M83",
            Album: "Hurry Up, We're Dreaming",
            Year: 2011,
            TrackNumber: 2,
            DiscNumber: 2,
            Genre: "Synthpop");

        var result = await SongsEndpoints.UpdateSongMetadata(song.Id, request, db, default);

        var ok = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal("Midnight City", saved.Title);
        Assert.Equal("M83", saved.Artist);
        Assert.Equal("M83", saved.AlbumArtist);
        Assert.Equal("Hurry Up, We're Dreaming", saved.Album);
        Assert.Equal(2011, saved.Year);
        Assert.Equal(2, saved.TrackNumber);
        Assert.Equal(2, saved.DiscNumber);
        Assert.Equal("Synthpop", saved.Genre);
        Assert.True(saved.OriginalMetadataCaptured);
        Assert.Equal("Old Title", saved.OriginalTitle);
        Assert.Equal("Old Album", saved.OriginalAlbum);
        Assert.True(saved.IsManuallyApproved);
        Assert.NotNull(saved.ManuallyApprovedAtUtc);
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
        Assert.Equal("/dest/M83/Old Album/02 Midnight City.flac", saved.PreviousDestinationPath);
    }

    [Theory]
    [InlineData(EnrichmentStatus.Pending)]
    [InlineData(EnrichmentStatus.Failed)]
    [InlineData(EnrichmentStatus.NeedsReview)]
    public async Task PatchMetadata_sends_a_track_nobody_matched_to_the_library(EnrichmentStatus status)
    {
        await using var db = CreateDbContext();
        var song = MakeSong(
            sourcePath: "/source/a.flac", fileName: "a.flac", status: status, buildStatus: LibraryBuildStatus.Failed);
        song.EnrichmentError = "No match";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        await SongsEndpoints.UpdateSongMetadata(song.Id, new UpdateSongMetadataRequest(Title: "New"), db, default);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(EnrichmentStatus.Matched, saved.EnrichmentStatus);
        Assert.Null(saved.EnrichmentError);
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
    }

    [Theory]
    [InlineData("M83", "M83", null)]
    [InlineData("Old Artist", "Old Artist; Guest", "id-1; id-2")]
    public async Task PatchMetadata_replaces_the_artist_list_only_when_the_artist_changes(
        string artist, string expectedArtists, string? expectedIds)
    {
        await using var db = CreateDbContext();
        var song = MakeSong(sourcePath: "/source/a.flac", fileName: "a.flac");
        song.Artist = "Old Artist";
        song.Artists = "Old Artist; Guest";
        song.ArtistMusicBrainzIds = "id-1; id-2";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        await SongsEndpoints.UpdateSongMetadata(song.Id, new UpdateSongMetadataRequest(Artist: artist), db, default);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(expectedArtists, saved.Artists);
        Assert.Equal(expectedIds, saved.ArtistMusicBrainzIds);
    }

    [Fact]
    public async Task PatchMetadata_returns_422_for_deleted_song()
    {
        await using var db = CreateDbContext();
        var song = MakeSong(sourcePath: "/source/deleted.flac", fileName: "deleted.flac");
        song.DeletedAtUtc = DateTime.UtcNow;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.UpdateSongMetadata(
            song.Id, new UpdateSongMetadataRequest(Title: "New"), db, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);
    }

    [Fact]
    public async Task PatchMetadata_returns_404_when_song_missing()
    {
        await using var db = CreateDbContext();

        var result = await SongsEndpoints.UpdateSongMetadata(
            9999, new UpdateSongMetadataRequest(Title: "New"), db, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, status.StatusCode);
    }

    [Fact]
    public async Task PatchMetadata_returns_400_for_non_positive_numeric_tags()
    {
        await using var db = CreateDbContext();
        var song = MakeSong(sourcePath: "/source/track.flac", fileName: "track.flac");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.UpdateSongMetadata(
            song.Id, new UpdateSongMetadataRequest(Year: 0), db, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
    }

    [Fact]
    public async Task PatchMetadata_clears_numeric_tags_when_clear_flags_are_set()
    {
        await using var db = CreateDbContext(withRebuildInterceptor: true);
        var song = MakeSong(
            sourcePath: "/source/clearable.flac",
            destinationPath: "/dest/M83/Hurry Up/02 Midnight City.flac",
            fileName: "02 Midnight City.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        song.Year = 2011;
        song.TrackNumber = 2;
        song.DiscNumber = 1;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.UpdateSongMetadata(
            song.Id,
            new UpdateSongMetadataRequest(ClearYear: true, ClearTrackNumber: true, ClearDiscNumber: true),
            db,
            default);

        var ok = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(valueResult.Value);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("Year").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("TrackNumber").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("DiscNumber").ValueKind);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Null(saved.Year);
        Assert.Null(saved.TrackNumber);
        Assert.Null(saved.DiscNumber);
        Assert.Equal(LibraryBuildStatus.Pending, saved.LibraryBuildStatus);
    }

    [Fact]
    public async Task PatchMetadata_preserves_existing_numeric_tags_when_omitted_without_clear_flags()
    {
        await using var db = CreateDbContext();
        var song = MakeSong(sourcePath: "/source/keep-nums.flac", fileName: "keep-nums.flac");
        song.Title = "Old Title";
        song.Year = 2011;
        song.TrackNumber = 2;
        song.DiscNumber = 1;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.UpdateSongMetadata(
            song.Id,
            new UpdateSongMetadataRequest(Title: "New Title"),
            db,
            default);

        var ok = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal("New Title", saved.Title);
        Assert.Equal(2011, saved.Year);
        Assert.Equal(2, saved.TrackNumber);
        Assert.Equal(1, saved.DiscNumber);
    }

    [Theory]
    [InlineData(2011, null, null, true, false, false)]
    [InlineData(null, 2, null, false, true, false)]
    [InlineData(null, null, 1, false, false, true)]
    public async Task PatchMetadata_returns_400_when_both_value_and_clear_flag_are_set(
        int? year,
        int? trackNumber,
        int? discNumber,
        bool clearYear,
        bool clearTrackNumber,
        bool clearDiscNumber)
    {
        await using var db = CreateDbContext();
        var song = MakeSong(sourcePath: "/source/conflict.flac", fileName: "conflict.flac");
        song.Year = 2010;
        song.TrackNumber = 5;
        song.DiscNumber = 2;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.UpdateSongMetadata(
            song.Id,
            new UpdateSongMetadataRequest(
                Year: year,
                TrackNumber: trackNumber,
                DiscNumber: discNumber,
                ClearYear: clearYear,
                ClearTrackNumber: clearTrackNumber,
                ClearDiscNumber: clearDiscNumber),
            db,
            default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);

        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.Equal(2010, saved.Year);
        Assert.Equal(5, saved.TrackNumber);
        Assert.Equal(2, saved.DiscNumber);
    }

    [Fact]
    public async Task PutCover_writes_cover_removes_stale_extensions_updates_db_and_prevents_caa_upgrade()
    {
        var destDir = "/dest/M83/Hurry Up";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/02 Midnight City.flac"] = new("audio"),
            [$"{destDir}/cover.jpg"] = new(JpegBytes),
        });
        var cache = new RecordingCoverResolutionCache();
        var thumbs = new RecordingCoverThumbnailService();
        var writer = CreateCoverWriter(fs, cache, thumbs);

        await using var db = CreateDbContext();
        var song = MakeSong(
            sourcePath: "/source/02 Midnight City.flac",
            destinationPath: $"{destDir}/02 Midnight City.flac",
            fileName: "02 Midnight City.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        song.Artist = "M83";
        song.AlbumArtist = "M83";
        song.Album = "Hurry Up";
        song.HasCoverArt = false;
        song.CoverUpdatedAtUtc = null;
        db.Songs.Add(song);
        // Simulate an earlier Cover Art Archive cover write for the same folder.
        db.LibraryWriteEvents.Add(new LibraryWriteEvent
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            RunId = Guid.NewGuid(),
            SongId = 1,
            Kind = LibraryWriteEventKind.AlbumCoverWritten,
            WrittenAtUtc = DateTime.UtcNow.AddHours(-1),
            AlbumFolder = destDir,
            FieldName = "Cover",
            NewValue = CoverArtSweepRules.CoverArtArchiveSource,
        });
        await db.SaveChangesAsync();

        var httpRequest = CreateMultipartFileRequest("cover.png", PngBytes, "image/png");
        var result = await SongsEndpoints.UploadSongCover(song.Id, httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, status.StatusCode);

        // New cover.png written; stale cover.jpg removed.
        Assert.True(fs.File.Exists($"{destDir}/cover.png"));
        Assert.Equal(PngBytes, fs.File.ReadAllBytes($"{destDir}/cover.png"));
        Assert.False(fs.File.Exists($"{destDir}/cover.jpg"));

        // Cache invalidated and thumbnails prewarmed.
        Assert.Contains(destDir, cache.InvalidatedPaths);
        Assert.Single(thumbs.Prewarmed);

        // Song row flagged and timestamped.
        var saved = await db.Songs.AsNoTracking().SingleAsync(s => s.Id == song.Id);
        Assert.True(saved.HasCoverArt);
        Assert.NotNull(saved.CoverUpdatedAtUtc);

        // Manual cover write event recorded, so CoverArtArchiveFolders excludes this folder.
        var coverWrites = await db.LibraryWriteEvents
            .AsNoTracking()
            .Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten && e.AlbumFolder != null)
            .Select(e => new CoverWriteRecord(e.Id, e.AlbumFolder!, e.WrittenAtUtc, e.NewValue))
            .ToListAsync();
        Assert.Contains(coverWrites, w => w.NewValue == "manual" && w.Folder == destDir);
        Assert.DoesNotContain(destDir, CoverArtSweepRules.CoverArtArchiveFolders(coverWrites));
    }

    [Fact]
    public async Task PutCover_accepts_webp_bytes()
    {
        var destDir = "/dest/Artist/Album";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/01 Track.flac"] = new("audio"),
        });
        var writer = CreateCoverWriter(fs);

        await using var db = CreateDbContext();
        var song = MakeSong(
            sourcePath: "/source/01 Track.flac",
            destinationPath: $"{destDir}/01 Track.flac",
            fileName: "01 Track.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var httpRequest = CreateMultipartFileRequest("art.webp", WebpBytes, "image/webp");
        var result = await SongsEndpoints.UploadSongCover(song.Id, httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status200OK, status.StatusCode);
        Assert.True(fs.File.Exists($"{destDir}/cover.webp"));
    }

    [Fact]
    public async Task PutCover_rejects_non_image_bytes_with_400_without_modifying_disk()
    {
        var destDir = "/dest/M83/Album";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/01 Track.flac"] = new("audio"),
            [$"{destDir}/cover.jpg"] = new(JpegBytes),
        });
        var writer = CreateCoverWriter(fs);

        await using var db = CreateDbContext();
        var song = MakeSong(
            sourcePath: "/source/01 Track.flac",
            destinationPath: $"{destDir}/01 Track.flac",
            fileName: "01 Track.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var badBytes = "<html>not an image</html>"u8.ToArray();
        var httpRequest = CreateMultipartFileRequest("evil.jpg", badBytes, "image/jpeg");
        var result = await SongsEndpoints.UploadSongCover(song.Id, httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
        Assert.Equal(JpegBytes, fs.File.ReadAllBytes($"{destDir}/cover.jpg"));
    }

    [Fact]
    public async Task PutCover_rejects_file_over_10MB_with_413_without_modifying_disk()
    {
        var destDir = "/dest/M83/Album";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{destDir}/01 Track.flac"] = new("audio"),
            [$"{destDir}/cover.jpg"] = new(JpegBytes),
        });
        var writer = CreateCoverWriter(fs);

        await using var db = CreateDbContext();
        var song = MakeSong(
            sourcePath: "/source/01 Track.flac",
            destinationPath: $"{destDir}/01 Track.flac",
            fileName: "01 Track.flac",
            status: EnrichmentStatus.Matched,
            buildStatus: LibraryBuildStatus.Done);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var oversized = new byte[SongsEndpoints.MaxCoverUploadBytes + 1];
        PngBytes.CopyTo(oversized, 0);
        var httpRequest = CreateMultipartFileRequest("huge.png", oversized, "image/png");
        var result = await SongsEndpoints.UploadSongCover(song.Id, httpRequest, db, writer, fs, default);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
        Assert.Equal(JpegBytes, fs.File.ReadAllBytes($"{destDir}/cover.jpg"));
        Assert.False(fs.File.Exists($"{destDir}/cover.png"));
    }

    private static SongMetadata MakeSong(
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

    private static MusicHoarderDbContext CreateDbContext(bool withRebuildInterceptor = false)
    {
        var builder = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"track-edit-{Guid.NewGuid():N}");

        if (withRebuildInterceptor)
        {
            var opts = new TestOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                AutoStartPipeline = true,
            });
            builder.AddInterceptors(new RebuildOnMetadataChangeInterceptor(opts));
        }

        return new MusicHoarderDbContext(builder.Options, new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser));
    }

    private static AlbumCoverWriter CreateCoverWriter(
        MockFileSystem fs,
        ICoverResolutionCache? cache = null,
        ICoverThumbnailService? thumbs = null)
    {
        var resolver = new CoverArtResolver(fs, new NoopEmbeddedPictureReader());
        return new AlbumCoverWriter(
            fs,
            resolver,
            new StubExternalCoverArtFetcher(),
            cache ?? new RecordingCoverResolutionCache(),
            thumbs ?? new RecordingCoverThumbnailService(),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions()),
            NullLogger<AlbumCoverWriter>.Instance);
    }

    private static HttpRequest CreateMultipartFileRequest(string fileName, byte[] bytes, string contentType)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = "multipart/form-data; boundary=----TestBoundary";
        var formFile = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType,
        };
        var files = new FormFileCollection { formFile };
        ctx.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(), files);
        return ctx.Request;
    }

    private sealed class NoopEmbeddedPictureReader : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string audioFilePath) => null;
    }

    private sealed class TestOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class RecordingCoverResolutionCache : ICoverResolutionCache
    {
        public List<string> InvalidatedPaths { get; } = [];
        public TimeSpan StatInterval => TimeSpan.FromMinutes(1);
        public bool TryGet(int songId, out CoverResolutionEntry? entry) { entry = null; return false; }
        public void Store(int songId, CoverResolutionEntry entry) { }
        public void NoteStat(int songId, DateTime nowUtc) { }
        public bool RestatDue(CoverResolutionEntry entry, DateTime nowUtc) => false;
        public void Invalidate(int songId) { }
        public void InvalidatePath(string directoryOrFilePath) => InvalidatedPaths.Add(directoryOrFilePath);
    }

    private sealed class RecordingCoverThumbnailService : ICoverThumbnailService
    {
        public List<string> Prewarmed { get; } = [];
        public string CacheDirectory => "/tmp/thumbs";
        public int ClampToBucket(int requestedSize) => requestedSize;
        public string? GetCachedPath(string identityPath, long identityStamp, int requestedSize) => null;
        public ResolvedCover? TryGetCachedThumbnail(string identityPath, int requestedSize) => null;
        public Task<ResolvedCover?> GetThumbnailAsync(ResolvedCover source, string identityPath, int requestedSize, CancellationToken ct = default)
            => Task.FromResult<ResolvedCover?>(null);
        public Task<ResolvedCover?> TryGetCachedThumbnailAsync(string identityPath, int requestedSize, CancellationToken ct = default)
            => Task.FromResult<ResolvedCover?>(null);
        public Task<string?> GetCachedPathAsync(string identityPath, long identityStamp, int requestedSize, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
        public void Prewarm(ResolvedCover source, string identityPath) => Prewarmed.Add(identityPath);
    }
}
