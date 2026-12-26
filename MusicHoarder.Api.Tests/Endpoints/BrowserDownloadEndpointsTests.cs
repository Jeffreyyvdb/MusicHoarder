using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Downloads;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Endpoints;

public class BrowserDownloadEndpointsTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-dl-test-");

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
    }

    private static MusicHoarderDbContext NewContext()
    {
        var opts = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicHoarderDbContext(opts);
    }

    private static MutableOptionsMonitor<MusicEnricherOptions> OptionsOf(Action<MusicEnricherOptions>? configure = null)
    {
        var opt = new MusicEnricherOptions
        {
            SourceDirectory = "/src",
            DestinationDirectory = "/dest",
            EnableDownloads = true,
        };
        configure?.Invoke(opt);
        return new MutableOptionsMonitor<MusicEnricherOptions>(opt);
    }

    private string WriteTempFile(string relativeName, byte[] payload)
    {
        var full = Path.Combine(_tmpDir.FullName, relativeName);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, payload);
        return full;
    }

    private static SongMetadata NewSong(
        Guid ownerId,
        string sourcePath,
        string? destinationPath,
        string fileName,
        string title,
        string artist,
        string album,
        int? trackNumber = null,
        int? durationSeconds = 180) => new()
        {
            OwnerUserId = ownerId,
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            FileName = fileName,
            Extension = Path.GetExtension(fileName),
            FileSizeBytes = File.Exists(destinationPath ?? sourcePath) ? new FileInfo(destinationPath ?? sourcePath).Length : 128,
            Title = title,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            TrackNumber = trackNumber,
            DurationSeconds = durationSeconds,
            LibraryBuildStatus = LibraryBuildStatus.Done,
            LastModifiedUtc = DateTime.UtcNow,
            IndexedAtUtc = DateTime.UtcNow,
        };

    private sealed class FakeTranscodeCache(TranscodeResult result) : ITranscodeCacheService
    {
        public int CallCount { get; private set; }
        public StreamFormat? LastFormat { get; private set; }
        public int? LastBitrate { get; private set; }

        public Task<TranscodeResult> GetOrTranscodeAsync(
            string sourcePath,
            StreamFormat format,
            int bitrate,
            DecodePool pool = DecodePool.Library,
            CancellationToken ct = default)
        {
            CallCount++;
            LastFormat = format;
            LastBitrate = bitrate;
            return Task.FromResult(result);
        }
    }

    /// <summary>
    /// Non-seekable, async-only write stream that throws if synchronous Write/Flush/Seek is invoked,
    /// proving that <see cref="ZipArchiveStreamResult"/> streams asynchronously without buffering.
    /// </summary>
    private sealed class AsyncOnlyNonSeekableStream : Stream
    {
        private readonly MemoryStream _sink = new();
        public byte[] ToArray() => _sink.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new InvalidOperationException("Synchronous Flush is not allowed.");
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("Synchronous Write is not allowed.");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _sink.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _sink.WriteAsync(buffer, offset, count, cancellationToken);
    }

    private static DefaultHttpContext CreateHttpContext(Stream responseBody)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var ctx = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
        };
        ctx.Response.Body = responseBody;
        return ctx;
    }

    private static async Task<string> ReadJsonBodyAsync(IResult result)
    {
        using var ms = new MemoryStream();
        var ctx = CreateHttpContext(ms);
        await result.ExecuteAsync(ctx);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // ── Single-track download ────────────────────────────────────────────────

    [Fact]
    public async Task DownloadSong_PrefersDestination_ReturnsAttachmentWithSanitizedFilename()
    {
        var src = WriteTempFile("src/raw.flac", "source-bytes"u8.ToArray());
        var dest = WriteTempFile("dest/built.flac", "dest-bytes"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, src, dest, "raw.flac", "Weird Fishes/Arpeggi", "Radiohead", "In Rainbows", trackNumber: 4);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.DownloadSong(
            song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None);

        var file = Assert.IsType<FileStreamHttpResult>(result);
        try
        {
            Assert.Equal("audio/flac", file.ContentType);
            Assert.Equal(dest, ((FileStream)file.FileStream).Name);
            Assert.NotNull(file.FileDownloadName);
            Assert.EndsWith(".flac", file.FileDownloadName);
            Assert.Contains("04 - Radiohead", file.FileDownloadName);
            Assert.DoesNotContain("/", file.FileDownloadName);
            Assert.DoesNotContain(_tmpDir.FullName, file.FileDownloadName);
        }
        finally
        {
            await file.FileStream.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadSong_TranscodeFormatAndBitrate_ReusesTranscodeCacheService()
    {
        var dest = WriteTempFile("dest/lossless.flac", "flac-data"u8.ToArray());
        var cachedMp3 = WriteTempFile("cache/transcoded.mp3", "mp3-data"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "lossless.flac", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cache = new FakeTranscodeCache(new TranscodeResult(TranscodeOutcome.Ok, cachedMp3, "audio/mpeg", "\"etag-1\"", FromCache: true));

        var result = await SongsEndpoints.DownloadSong(
            song.Id, "mp3", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None,
            bitrate: 256, transcodeCache: cache);

        var file = Assert.IsType<FileStreamHttpResult>(result);
        try
        {
            Assert.Equal(StreamFormat.Mp3, cache.LastFormat);
            Assert.Equal(256, cache.LastBitrate);
            Assert.Equal("audio/mpeg", file.ContentType);
            Assert.EndsWith(".mp3", file.FileDownloadName);
            Assert.Equal(cachedMp3, ((FileStream)file.FileStream).Name);
        }
        finally
        {
            await file.FileStream.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadSong_LossySourceAtOrBelowTargetBitrate_SkipsTranscodeAndServesOriginal()
    {
        var dest = WriteTempFile("dest/small.mp3", "original-mp3"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "small.mp3", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        song.Bitrate = 128;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cache = new FakeTranscodeCache(new TranscodeResult(TranscodeOutcome.Failed, null, null, null, FromCache: false));

        var result = await SongsEndpoints.DownloadSong(
            song.Id, "opus", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None,
            bitrate: 128, transcodeCache: cache);

        var file = Assert.IsType<FileStreamHttpResult>(result);
        try
        {
            Assert.Equal(0, cache.CallCount);
            Assert.Equal("audio/mpeg", file.ContentType);
            Assert.EndsWith(".mp3", file.FileDownloadName);
            Assert.Equal(dest, ((FileStream)file.FileStream).Name);
        }
        finally
        {
            await file.FileStream.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadSong_TranscodeWithoutCacheService_Returns503()
    {
        var dest = WriteTempFile("dest/lossless-no-cache.flac", "flac-data"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "lossless-no-cache.flac", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.DownloadSong(
            song.Id, "mp3", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None,
            bitrate: 256, transcodeCache: null);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, problem.StatusCode);
    }

    [Fact]
    public async Task DownloadSong_TranscodeBusy_Returns503WithRetryAfter()
    {
        var dest = WriteTempFile("dest/lossless-busy.flac", "flac-data"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "lossless-busy.flac", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cache = new FakeTranscodeCache(new TranscodeResult(TranscodeOutcome.Busy, null, null, null, FromCache: false));

        var result = await SongsEndpoints.DownloadSong(
            song.Id, "aac", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None,
            bitrate: 192, transcodeCache: cache);

        using var ms = new MemoryStream();
        var ctx = CreateHttpContext(ms);
        await result.ExecuteAsync(ctx);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
        Assert.Equal("2", ctx.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task DownloadSong_TranscodeUnavailable_Returns503()
    {
        var dest = WriteTempFile("dest/lossless-unavail.flac", "flac-data"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "lossless-unavail.flac", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cache = new FakeTranscodeCache(new TranscodeResult(TranscodeOutcome.Unavailable, null, null, null, FromCache: false));

        var result = await SongsEndpoints.DownloadSong(
            song.Id, "opus", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None,
            bitrate: 192, transcodeCache: cache);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, problem.StatusCode);
    }

    [Fact]
    public async Task DownloadSong_TranscodeFailed_Returns500()
    {
        var dest = WriteTempFile("dest/lossless-failed.flac", "flac-data"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "lossless-failed.flac", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cache = new FakeTranscodeCache(new TranscodeResult(TranscodeOutcome.Failed, null, null, null, FromCache: false));

        var result = await SongsEndpoints.DownloadSong(
            song.Id, "mp3", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None,
            bitrate: 320, transcodeCache: cache);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.StatusCode);
        Assert.Contains("download", problem.ProblemDetails.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadSong_Disabled_Returns403()
    {
        await using var db = NewContext();
        var result = await SongsEndpoints.DownloadSong(
            1, null, db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(o => o.EnableDownloads = false), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task DownloadSong_UnauthorizedOrMissing_Returns404WithoutLeakingPaths()
    {
        await using var db = NewContext();
        var secretPath = "/mnt/private-nas/secret-folder/track.flac";
        var song = NewSong(TestUsers.OwnerId, secretPath, secretPath, "track.flac", "Hidden", "Artist", "Album");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        // Missing file on disk for owner must still not leak host paths.
        var missingResult = await SongsEndpoints.DownloadSong(
            song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)missingResult).StatusCode);
        var missingBody = await ReadJsonBodyAsync(missingResult);
        Assert.DoesNotContain("/mnt/private-nas", missingBody);

        // Unauthorized member gets uniform 404.
        var unauthResult = await SongsEndpoints.DownloadSong(
            song.Id, null, db, TestLibraryScope.For(TestUsers.FriendId), OptionsOf(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)unauthResult).StatusCode);
    }

    [Theory]
    [InlineData("wav", null)]
    [InlineData("bogus", null)]
    [InlineData("mp3", 999)]
    public async Task DownloadSong_InvalidFormatOrBitrate_Returns400(string? format, int? bitrate)
    {
        await using var db = NewContext();
        var result = await SongsEndpoints.DownloadSong(
            1, format, db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None, bitrate: bitrate);

        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)result).StatusCode);
    }

    // ── Album streaming ZIP download ─────────────────────────────────────────

    [Fact]
    public async Task DownloadAlbum_StreamsStoreModeZip_InTrackOrder_OnAsyncOnlyNonSeekableStream()
    {
        var albumDir = Path.Combine(_tmpDir.FullName, "Radiohead", "In Rainbows");
        var t2Path = WriteTempFile("Radiohead/In Rainbows/02 - Bodysnatchers.flac", "track-two-payload"u8.ToArray());
        var t1Path = WriteTempFile("Radiohead/In Rainbows/01 - 15 Step.flac", "track-one-payload"u8.ToArray());

        await using var db = NewContext();
        // Insert out of track order to verify AlbumProjection sorts them by track number.
        db.Songs.Add(NewSong(TestUsers.OwnerId, t2Path, t2Path, "02 - Bodysnatchers.flac", "Bodysnatchers", "Radiohead", "In Rainbows", trackNumber: 2));
        db.Songs.Add(NewSong(TestUsers.OwnerId, t1Path, t1Path, "01 - 15 Step.flac", "15 Step", "Radiohead", "In Rainbows", trackNumber: 1));
        await db.SaveChangesAsync();

        var adminScope = TestLibraryScope.For(new CurrentUser(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"));

        // A member cannot look up an album by raw server folder path.
        var memberByFolder = await AlbumsEndpoints.DownloadAlbum(
            key: albumDir,
            db: db,
            scopeResolver: TestLibraryScope.For(TestUsers.OwnerId),
            options: OptionsOf(),
            ct: CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)memberByFolder).StatusCode);

        // Admin downloads by folder key; member downloads by NameKey ("radiohead::in rainbows").
        var result = await AlbumsEndpoints.DownloadAlbum(
            key: albumDir,
            db: db,
            scopeResolver: adminScope,
            options: OptionsOf(),
            ct: CancellationToken.None);

        var zipResult = Assert.IsType<ZipArchiveStreamResult>(result);
        using var asyncStream = new AsyncOnlyNonSeekableStream();
        var ctx = CreateHttpContext(asyncStream);
        await zipResult.ExecuteAsync(ctx);

        Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
        Assert.Equal("application/zip", ctx.Response.ContentType);
        Assert.Contains("attachment", ctx.Response.Headers.ContentDisposition.ToString());
        Assert.Contains("Radiohead - In Rainbows.zip", ctx.Response.Headers.ContentDisposition.ToString());

        using var verifyMs = new MemoryStream(asyncStream.ToArray());
        using var archive = new ZipArchive(verifyMs, ZipArchiveMode.Read);
        Assert.Equal(2, archive.Entries.Count);
        Assert.Equal("01 - 15 Step.flac", archive.Entries[0].FullName);
        Assert.Equal("02 - Bodysnatchers.flac", archive.Entries[1].FullName);

        // Store mode (no deflate compression): compressed length equals uncompressed length.
        foreach (var entry in archive.Entries)
        {
            Assert.Equal(entry.Length, entry.CompressedLength);
            Assert.DoesNotContain(_tmpDir.FullName, entry.FullName);
        }

        using var reader0 = new StreamReader(archive.Entries[0].Open());
        Assert.Equal("track-one-payload", await reader0.ReadToEndAsync());
    }

    [Fact]
    public async Task DownloadAlbum_ExceedsTrackOrByteLimit_Returns413BeforeStreaming()
    {
        var t1Path = WriteTempFile("Artist/Big/01.flac", new byte[1024]);
        var t2Path = WriteTempFile("Artist/Big/02.flac", new byte[1024]);

        await using var db = NewContext();
        db.Songs.Add(NewSong(TestUsers.OwnerId, t1Path, t1Path, "01.flac", "One", "Artist", "Big", trackNumber: 1));
        db.Songs.Add(NewSong(TestUsers.OwnerId, t2Path, t2Path, "02.flac", "Two", "Artist", "Big", trackNumber: 2));
        await db.SaveChangesAsync();

        var trackLimitResult = await AlbumsEndpoints.DownloadAlbum(
            key: "artist::big",
            db: db,
            scopeResolver: TestLibraryScope.For(TestUsers.OwnerId),
            options: OptionsOf(o => o.DownloadZipMaxTracks = 1),
            ct: CancellationToken.None);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, ((IStatusCodeHttpResult)trackLimitResult).StatusCode);
        var body = await ReadJsonBodyAsync(trackLimitResult);
        Assert.Contains("zip_track_limit_exceeded", body);

        // Direct byte-limit check via ZipArchiveStreamResult.ValidateLimits.
        var bigEntries = new List<ZipTrackEntry>
        {
            new("01.flac", t1Path, 2 * 1024 * 1024),
        };
        var byteLimitResult = ZipArchiveStreamResult.ValidateLimits(
            bigEntries,
            new MusicEnricherOptions { DownloadZipMaxBytes = 1024 * 1024 });
        Assert.NotNull(byteLimitResult);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, ((IStatusCodeHttpResult)byteLimitResult).StatusCode);
    }

    [Fact]
    public async Task DownloadAlbum_ConcurrencyGateSaturated_Returns503WithRetryAfter()
    {
        var t1Path = WriteTempFile("Artist/Single/01.flac", "hello"u8.ToArray());
        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);
        using var held = await gate.TryAcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(held);

        var zipResult = new ZipArchiveStreamResult(
            "Single.zip",
            [new ZipTrackEntry("01.flac", t1Path, 5)],
            gate,
            acquireTimeout: TimeSpan.FromMilliseconds(20));

        using var ms = new MemoryStream();
        var ctx = CreateHttpContext(ms);
        await zipResult.ExecuteAsync(ctx);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
        Assert.Equal("5", ctx.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task DownloadAlbum_DisabledReturns403_AndUnknownKeyReturns404()
    {
        await using var db = NewContext();

        var disabled = await AlbumsEndpoints.DownloadAlbum(
            "some-key", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(o => o.EnableDownloads = false), CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)disabled).StatusCode);

        var missing = await AlbumsEndpoints.DownloadAlbum(
            "nonexistent-key", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)missing).StatusCode);
    }

    // ── Playlist ZIP, M3U8, and CSV exports ──────────────────────────────────

    [Fact]
    public async Task PlaylistExport_Zip_M3u8_And_Csv_WorkAndRedactHostPathsForMembers()
    {
        var destRoot = Path.Combine(_tmpDir.FullName, "Library");
        var song1Path = WriteTempFile("Library/Radiohead/In Rainbows/01 - 15 Step.flac", "s1"u8.ToArray());
        var song2Path = WriteTempFile("Library/Daft Punk/Discovery/01 - One More Time.mp3", "s2"u8.ToArray());

        await using var db = NewContext();
        var s1 = NewSong(TestUsers.OwnerId, song1Path, song1Path, "01 - 15 Step.flac", "15 Step", "Radiohead", "In Rainbows", trackNumber: 1, durationSeconds: 237);
        s1.Year = 2007;
        s1.Isrc = "GBAYE0701234";
        var s2 = NewSong(TestUsers.OwnerId, song2Path, song2Path, "01 - One More Time.mp3", "One, \"More\" Time", "Daft Punk", "Discovery", trackNumber: 1, durationSeconds: 320);
        db.Songs.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var playlist = new Playlist
        {
            OwnerUserId = TestUsers.OwnerId,
            Name = "Road Trip",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Entries =
            [
                new PlaylistEntry { SongId = s1.Id, Position = 0, AddedAtUtc = DateTime.UtcNow },
                new PlaylistEntry { SongId = s2.Id, Position = 1, AddedAtUtc = DateTime.UtcNow },
            ],
        };
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var opts = OptionsOf(o => o.DestinationDirectory = destRoot);

        var ownerAdminScope = TestLibraryScope.For(new CurrentUser(TestUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner"));

        // 1. ZIP
        var zipResult = await PlaylistsEndpoints.DownloadPlaylistZip(
            playlist.Id, db, ownerAdminScope, opts, CancellationToken.None);
        var zipStreamResult = Assert.IsType<ZipArchiveStreamResult>(zipResult);
        using (var asyncStream = new AsyncOnlyNonSeekableStream())
        {
            var ctx = CreateHttpContext(asyncStream);
            await zipStreamResult.ExecuteAsync(ctx);
            using var verifyMs = new MemoryStream(asyncStream.ToArray());
            using var archive = new ZipArchive(verifyMs, ZipArchiveMode.Read);
            Assert.Equal(2, archive.Entries.Count);
            Assert.Equal("01 - Radiohead - 15 Step.flac", archive.Entries[0].FullName);
            Assert.Equal("02 - Daft Punk - One, More Time.mp3", archive.Entries[1].FullName);
        }

        // 2. Owner (Admin) M3U8 (relative paths from Playlists folder, no absolute root)
        var ownerM3u = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "m3u8", db, ownerAdminScope, opts, CancellationToken.None);
        var ownerM3uFile = Assert.IsType<FileContentHttpResult>(ownerM3u);
        Assert.Equal("Road Trip.m3u8", ownerM3uFile.FileDownloadName);
        var ownerM3uText = Encoding.UTF8.GetString(ownerM3uFile.FileContents.ToArray());
        Assert.StartsWith("#EXTM3U\n", ownerM3uText);
        Assert.Contains("#EXTINF:237,Radiohead - 15 Step\n", ownerM3uText);
        Assert.Contains("../Radiohead/In Rainbows/01 - 15 Step.flac\n", ownerM3uText);
        Assert.DoesNotContain(destRoot, ownerM3uText);

        // 3. Non-owner member M3U8 (host paths completely redacted to clean filenames)
        var memberScope = TestLibraryScope.For(TestUsers.OwnerId);
        var memberM3u = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "m3u8", db, memberScope, opts, CancellationToken.None);
        var memberM3uFile = Assert.IsType<FileContentHttpResult>(memberM3u);
        var memberM3uText = Encoding.UTF8.GetString(memberM3uFile.FileContents.ToArray());
        Assert.DoesNotContain("../", memberM3uText);
        Assert.DoesNotContain(destRoot, memberM3uText);
        Assert.Contains("01 - Radiohead - 15 Step.flac\n", memberM3uText);

        // 4. CSV (RFC 4180 quoting, no host paths)
        var csvResult = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "csv", db, TestLibraryScope.For(TestUsers.OwnerId), opts, CancellationToken.None);
        var csvFile = Assert.IsType<FileContentHttpResult>(csvResult);
        Assert.Equal("Road Trip.csv", csvFile.FileDownloadName);
        var csvText = Encoding.UTF8.GetString(csvFile.FileContents.ToArray());
        Assert.StartsWith("Position,Title,Artist,Album,AlbumArtist,TrackNumber,Year,DurationSeconds,Format,Isrc\r\n", csvText);
        Assert.Contains("1,15 Step,Radiohead,In Rainbows,Radiohead,1,2007,237,FLAC,GBAYE0701234", csvText);
        Assert.Contains("2,\"One, \"\"More\"\" Time\",Daft Punk,Discovery,Daft Punk,1,,320,MP3,", csvText);
        Assert.DoesNotContain(destRoot, csvText);

        // 5. Disabled returns 403
        var disabled = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "csv", db, TestLibraryScope.For(TestUsers.OwnerId), OptionsOf(o => o.EnableDownloads = false), CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)disabled).StatusCode);

        // 6. Invalid format returns 400
        var badFormat = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "xml", db, TestLibraryScope.For(TestUsers.OwnerId), opts, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)badFormat).StatusCode);

        // 7. Missing / unauthorized playlist returns 404
        var missing = await PlaylistsEndpoints.ExportPlaylistFile(
            99999, "m3u8", db, TestLibraryScope.For(TestUsers.OwnerId), opts, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)missing).StatusCode);
    }

    // ── Pre-flight validation ────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAlbum_Preflight_ReturnsMetadataOrValidationErrorsWithoutStreaming()
    {
        var t1Path = WriteTempFile("Radiohead/In Rainbows/01 - 15 Step.flac", new byte[1200]);
        var t2Path = WriteTempFile("Radiohead/In Rainbows/02 - Bodysnatchers.flac", new byte[800]);

        await using var db = NewContext();
        db.Songs.Add(NewSong(TestUsers.OwnerId, t1Path, t1Path, "01 - 15 Step.flac", "15 Step", "Radiohead", "In Rainbows", trackNumber: 1));
        db.Songs.Add(NewSong(TestUsers.OwnerId, t2Path, t2Path, "02 - Bodysnatchers.flac", "Bodysnatchers", "Radiohead", "In Rainbows", trackNumber: 2));
        await db.SaveChangesAsync();

        var scope = TestLibraryScope.For(TestUsers.OwnerId);
        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);

        // 1. Valid preflight returns 200 JSON with filename, trackCount, and byteSize.
        var okResult = await AlbumsEndpoints.DownloadAlbum(
            key: "radiohead::in rainbows",
            db: db,
            scopeResolver: scope,
            options: OptionsOf(),
            ct: CancellationToken.None,
            zipGate: gate,
            preflight: true);

        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)okResult).StatusCode);
        var okBody = await ReadJsonBodyAsync(okResult);
        Assert.Contains("\"fileName\":\"Radiohead - In Rainbows.zip\"", okBody);
        Assert.Contains("\"trackCount\":2", okBody);
        Assert.Contains("\"byteSize\":2000", okBody);

        // 2. Track limit exceeded returns 413 JSON payload.
        var tooManyResult = await AlbumsEndpoints.DownloadAlbum(
            key: "radiohead::in rainbows",
            db: db,
            scopeResolver: scope,
            options: OptionsOf(o => o.DownloadZipMaxTracks = 1),
            ct: CancellationToken.None,
            zipGate: gate,
            preflight: true);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, ((IStatusCodeHttpResult)tooManyResult).StatusCode);
        var tooManyBody = await ReadJsonBodyAsync(tooManyResult);
        Assert.Contains("zip_track_limit_exceeded", tooManyBody);

        // 3. Concurrency gate saturated returns 503 with Retry-After header.
        using (var held = await gate.TryAcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
        {
            Assert.NotNull(held);
            var busyResult = await AlbumsEndpoints.DownloadAlbum(
                key: "radiohead::in rainbows",
                db: db,
                scopeResolver: scope,
                options: OptionsOf(),
                ct: CancellationToken.None,
                zipGate: gate,
                preflight: true);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)busyResult).StatusCode);
            using var ms = new MemoryStream();
            var ctx = CreateHttpContext(ms);
            await busyResult.ExecuteAsync(ctx);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
            Assert.Equal("5", ctx.Response.Headers.RetryAfter.ToString());
        }
    }

    [Fact]
    public async Task PlaylistDownloadAndExport_Preflight_ReturnsMetadataAndErrors()
    {
        var s1Path = WriteTempFile("Library/01.flac", new byte[512]);
        var s2Path = WriteTempFile("Library/02.flac", new byte[1024]);

        await using var db = NewContext();
        var s1 = NewSong(TestUsers.OwnerId, s1Path, s1Path, "01.flac", "One", "Artist", "Album", trackNumber: 1);
        var s2 = NewSong(TestUsers.OwnerId, s2Path, s2Path, "02.flac", "Two", "Artist", "Album", trackNumber: 2);
        db.Songs.AddRange(s1, s2);
        await db.SaveChangesAsync();

        var playlist = new Playlist
        {
            OwnerUserId = TestUsers.OwnerId,
            Name = "Late Night",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Entries =
            [
                new PlaylistEntry { SongId = s1.Id, Position = 0, AddedAtUtc = DateTime.UtcNow },
                new PlaylistEntry { SongId = s2.Id, Position = 1, AddedAtUtc = DateTime.UtcNow },
            ],
        };
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var scope = TestLibraryScope.For(TestUsers.OwnerId);
        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);

        var zipPreflight = await PlaylistsEndpoints.DownloadPlaylistZip(
            playlist.Id, db, scope, OptionsOf(), CancellationToken.None, zipGate: gate, preflight: true);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)zipPreflight).StatusCode);
        var zipBody = await ReadJsonBodyAsync(zipPreflight);
        Assert.Contains("\"fileName\":\"Late Night.zip\"", zipBody);
        Assert.Contains("\"trackCount\":2", zipBody);
        Assert.Contains("\"byteSize\":1536", zipBody);

        var m3uPreflight = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "m3u8", db, scope, OptionsOf(), CancellationToken.None, preflight: true);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)m3uPreflight).StatusCode);
        var m3uBody = await ReadJsonBodyAsync(m3uPreflight);
        Assert.Contains("\"fileName\":\"Late Night.m3u8\"", m3uBody);
        Assert.Contains("\"trackCount\":2", m3uBody);

        var csvPreflight = await PlaylistsEndpoints.ExportPlaylistFile(
            playlist.Id, "csv", db, scope, OptionsOf(), CancellationToken.None, preflight: true);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)csvPreflight).StatusCode);
        var csvBody = await ReadJsonBodyAsync(csvPreflight);
        Assert.Contains("\"fileName\":\"Late Night.csv\"", csvBody);
        Assert.Contains("\"trackCount\":2", csvBody);

        var disabled = await PlaylistsEndpoints.DownloadPlaylistZip(
            playlist.Id, db, scope, OptionsOf(o => o.EnableDownloads = false), CancellationToken.None, zipGate: gate, preflight: true);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)disabled).StatusCode);
    }

    [Fact]
    public async Task DownloadSong_Preflight_ReturnsMetadataOr404()
    {
        var dest = WriteTempFile("dest/built.flac", new byte[2048]);

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, dest, dest, "raw.flac", "Reckoner", "Radiohead", "In Rainbows", trackNumber: 7);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var scope = TestLibraryScope.For(TestUsers.OwnerId);
        var okResult = await SongsEndpoints.DownloadSong(
            song.Id, null, db, scope, OptionsOf(), CancellationToken.None, preflight: true);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)okResult).StatusCode);
        var okBody = await ReadJsonBodyAsync(okResult);
        Assert.Contains("\"fileName\":\"07 - Radiohead - Reckoner.flac\"", okBody);
        Assert.Contains("\"trackCount\":1", okBody);
        Assert.Contains("\"byteSize\":2048", okBody);

        var missingResult = await SongsEndpoints.DownloadSong(
            99999, null, db, scope, OptionsOf(), CancellationToken.None, preflight: true);
        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)missingResult).StatusCode);
    }

    // ── Bounded async ZIP preparation & single-stat resolution ──────────────

    [Fact]
    public void ResolveAudioFileInfo_PrefersDestination_FallsBackToSource_AndReturnsNullWhenMissing()
    {
        var src = WriteTempFile("resolve/src.flac", "src-payload"u8.ToArray());
        var dest = WriteTempFile("resolve/dest.flac", "dest-payload-longer"u8.ToArray());
        var missing = Path.Combine(_tmpDir.FullName, "resolve/missing.flac");

        var preferred = SongsEndpoints.ResolveAudioFileInfo(dest, src);
        Assert.NotNull(preferred);
        Assert.Equal(dest, preferred.FullName);
        Assert.Equal("dest-payload-longer".Length, preferred.Length);

        var fallback = SongsEndpoints.ResolveAudioFileInfo(missing, src);
        Assert.NotNull(fallback);
        Assert.Equal(src, fallback.FullName);
        Assert.Equal("src-payload".Length, fallback.Length);

        Assert.Null(SongsEndpoints.ResolveAudioFileInfo(missing, missing));
        Assert.Null(SongsEndpoints.ResolveAudioFileInfo(null, null));
    }

    [Fact]
    public async Task ZipExportPreparer_WhenGateSaturated_Returns503WithRetryAfterWithoutStattingDisk()
    {
        var trackPath = WriteTempFile("busy/01.flac", "hello"u8.ToArray());
        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);
        using var held = await gate.TryAcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(held);

        var statCalls = 0;
        var result = await ZipExportPreparer.PrepareAsync(
            "Busy.zip",
            [new ZipSong(trackPath, trackPath, "01.flac", ".flac", "One", "Artist", 1)],
            includeArtist: false,
            "album",
            OptionsOf().Value,
            gate,
            CancellationToken.None,
            acquireTimeout: TimeSpan.FromMilliseconds(20),
            resolveFileInfo: (dest, src) =>
            {
                Interlocked.Increment(ref statCalls);
                return SongsEndpoints.ResolveAudioFileInfo(dest, src);
            });

        Assert.Equal(0, statCalls);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)result).StatusCode);

        using var ms = new MemoryStream();
        var ctx = CreateHttpContext(ms);
        await result.ExecuteAsync(ctx);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
        Assert.Equal("5", ctx.Response.Headers.RetryAfter.ToString());
        var body = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains(ZipBusyResult.ProblemDetail, body);
    }

    [Fact]
    public async Task DownloadAlbumAndPlaylistZip_WhenGateSaturated_Return503WithRetryAfter()
    {
        var trackPath = WriteTempFile("Saturated/Album/01.flac", "audio-bytes"u8.ToArray());

        await using var db = NewContext();
        var song = NewSong(TestUsers.OwnerId, trackPath, trackPath, "01.flac", "Track One", "Saturated", "Album", trackNumber: 1);
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var playlist = new Playlist
        {
            OwnerUserId = TestUsers.OwnerId,
            Name = "Busy Playlist",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Entries = [new PlaylistEntry { SongId = song.Id, Position = 0, AddedAtUtc = DateTime.UtcNow }],
        };
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);
        using var held = await gate.TryAcquireAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(held);

        var albumResult = await AlbumsEndpoints.DownloadAlbum(
            key: "saturated::album",
            db: db,
            scopeResolver: TestLibraryScope.For(TestUsers.OwnerId),
            options: OptionsOf(),
            ct: CancellationToken.None,
            zipGate: gate);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)albumResult).StatusCode);
        using (var ms = new MemoryStream())
        {
            var ctx = CreateHttpContext(ms);
            await albumResult.ExecuteAsync(ctx);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
            Assert.Equal("5", ctx.Response.Headers.RetryAfter.ToString());
        }

        var playlistResult = await PlaylistsEndpoints.DownloadPlaylistZip(
            playlist.Id,
            db,
            TestLibraryScope.For(TestUsers.OwnerId),
            OptionsOf(),
            CancellationToken.None,
            zipGate: gate);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)playlistResult).StatusCode);
        using (var ms = new MemoryStream())
        {
            var ctx = CreateHttpContext(ms);
            await playlistResult.ExecuteAsync(ctx);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
            Assert.Equal("5", ctx.Response.Headers.RetryAfter.ToString());
        }
    }

    [Fact]
    public async Task ZipExportPreparer_ExceedsTrackLimit_StopsAfterMaxTracksPlusOne_AndReleasesLease()
    {
        var trackPath = WriteTempFile("many/track.flac", new byte[1024]);
        var songs = Enumerable.Range(1, 50)
            .Select(i => new ZipSong(trackPath, trackPath, $"{i:00}.flac", ".flac", $"Track {i}", "Artist", i))
            .ToList();

        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);
        var statCalls = 0;

        var result = await ZipExportPreparer.PrepareAsync(
            "Huge.zip",
            songs,
            includeArtist: true,
            "playlist",
            OptionsOf(o => o.DownloadZipMaxTracks = 3).Value,
            gate,
            CancellationToken.None,
            acquireTimeout: TimeSpan.FromMilliseconds(50),
            resolveFileInfo: (dest, src) =>
            {
                Interlocked.Increment(ref statCalls);
                return SongsEndpoints.ResolveAudioFileInfo(dest, src);
            });

        Assert.Equal(4, statCalls);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, ((IStatusCodeHttpResult)result).StatusCode);
        var body = await ReadJsonBodyAsync(result);
        Assert.Contains("zip_track_limit_exceeded", body);
        Assert.Contains("\"maxTracks\":3", body);
        Assert.Contains("\"trackCount\":4", body);

        using var reacquired = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(reacquired);
    }

    [Fact]
    public async Task ZipExportPreparer_ExceedsByteLimit_StopsEarly_AndReleasesLease()
    {
        var chunkPath = WriteTempFile("bytes/chunk.flac", new byte[600 * 1024]);
        var songs = Enumerable.Range(1, 10)
            .Select(i => new ZipSong(chunkPath, chunkPath, $"{i:00}.flac", ".flac", $"Track {i}", "Artist", i))
            .ToList();

        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);
        var statCalls = 0;

        var result = await ZipExportPreparer.PrepareAsync(
            "BigBytes.zip",
            songs,
            includeArtist: false,
            "album",
            OptionsOf(o => o.DownloadZipMaxBytes = 1024L * 1024L).Value,
            gate,
            CancellationToken.None,
            acquireTimeout: TimeSpan.FromMilliseconds(50),
            resolveFileInfo: (dest, src) =>
            {
                Interlocked.Increment(ref statCalls);
                return SongsEndpoints.ResolveAudioFileInfo(dest, src);
            });

        Assert.Equal(2, statCalls);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, ((IStatusCodeHttpResult)result).StatusCode);
        var body = await ReadJsonBodyAsync(result);
        Assert.Contains("zip_size_limit_exceeded", body);

        using var reacquired = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(reacquired);
    }

    [Fact]
    public async Task ZipExportPreparer_WhenCanceledMidPreparation_AbortsRemainingStats_AndReleasesLease()
    {
        var trackPath = WriteTempFile("cancel/track.flac", "payload"u8.ToArray());
        var songs = Enumerable.Range(1, 20)
            .Select(i => new ZipSong(trackPath, trackPath, $"{i:00}.flac", ".flac", $"Track {i}", "Artist", i))
            .ToList();

        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);
        using var cts = new CancellationTokenSource();
        var statCalls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ZipExportPreparer.PrepareAsync(
                "Canceled.zip",
                songs,
                includeArtist: true,
                "playlist",
                OptionsOf().Value,
                gate,
                cts.Token,
                acquireTimeout: TimeSpan.FromMilliseconds(50),
                resolveFileInfo: (dest, src) =>
                {
                    if (Interlocked.Increment(ref statCalls) == 2)
                        cts.Cancel();
                    return SongsEndpoints.ResolveAudioFileInfo(dest, src);
                }));

        Assert.Equal(2, statCalls);

        using var reacquired = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(reacquired);
    }

    [Fact]
    public async Task ZipExportPreparer_Success_TransfersLeaseWithoutDoubleAcquire_AndReleasesAfterStreaming()
    {
        var trackPath = WriteTempFile("lease/01.flac", "stream-me"u8.ToArray());
        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);

        var result = await ZipExportPreparer.PrepareAsync(
            "Lease.zip",
            [new ZipSong(trackPath, trackPath, "01.flac", ".flac", "One", "Artist", 1)],
            includeArtist: false,
            "album",
            OptionsOf().Value,
            gate,
            CancellationToken.None,
            acquireTimeout: TimeSpan.FromMilliseconds(50));

        var zipResult = Assert.IsType<ZipArchiveStreamResult>(result);

        // Slot must remain held between preparation and streaming.
        using (var contested = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None))
            Assert.Null(contested);

        // Streaming must reuse the transferred lease (not deadlock/503 trying to acquire a 2nd slot).
        using var asyncStream = new AsyncOnlyNonSeekableStream();
        var ctx = CreateHttpContext(asyncStream);
        await zipResult.ExecuteAsync(ctx);
        Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);

        // Slot must be released once streaming completes.
        using var reacquired = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(reacquired);
    }

    [Fact]
    public async Task ZipExportPreparer_NoExistingFiles_Returns404_AndReleasesLease()
    {
        var missingPath = Path.Combine(_tmpDir.FullName, "missing/01.flac");
        using var gate = new ZipDownloadConcurrencyGate(maxConcurrency: 1);

        var result = await ZipExportPreparer.PrepareAsync(
            "Empty.zip",
            [new ZipSong(missingPath, missingPath, "01.flac", ".flac", "Missing", "Artist", 1)],
            includeArtist: true,
            "playlist",
            OptionsOf().Value,
            gate,
            CancellationToken.None,
            acquireTimeout: TimeSpan.FromMilliseconds(50));

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);

        using var reacquired = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(reacquired);
    }

    [Fact]
    public void ZipExportPreparer_OffloadsStatCallsOffCallerThread()
    {
        var trackPath = WriteTempFile("offload/01.flac", "audio"u8.ToArray());
        var callerThreadId = 0;
        var statThreadId = 0;
        Exception? failure = null;

        var dedicated = new Thread(() =>
        {
            try
            {
                callerThreadId = Environment.CurrentManagedThreadId;
                var result = ZipExportPreparer.PrepareAsync(
                    "Offload.zip",
                    [new ZipSong(trackPath, trackPath, "01.flac", ".flac", "One", "Artist", 1)],
                    includeArtist: false,
                    "album",
                    OptionsOf().Value,
                    gate: null,
                    CancellationToken.None,
                    resolveFileInfo: (dest, src) =>
                    {
                        statThreadId = Environment.CurrentManagedThreadId;
                        return SongsEndpoints.ResolveAudioFileInfo(dest, src);
                    }).GetAwaiter().GetResult();
                Assert.IsType<ZipArchiveStreamResult>(result);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        dedicated.Start();
        dedicated.Join();

        Assert.Null(failure);
        Assert.NotEqual(0, callerThreadId);
        Assert.NotEqual(0, statThreadId);
        Assert.NotEqual(callerThreadId, statThreadId);
    }
}
