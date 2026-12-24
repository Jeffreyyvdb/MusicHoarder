using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;
using MusicHoarder.Api.Tests.Audio;

namespace MusicHoarder.Api.Tests.Endpoints;

public class SongMediaEndpointsTests : IDisposable
{
    // ── temp directory ────────────────────────────────────────────────────────
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-test-");

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
    }

    // ── helpers ───────────────────────────────────────────────────────────────
    private static MusicHoarderDbContext NewContext() =>
        new(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private static SongMetadata NewSong(string sourcePath, string fileName) => new()
    {
        OwnerUserId = WellKnownUsers.OwnerId,
        SourcePath = sourcePath,
        FileName = fileName,
        Extension = Path.GetExtension(fileName),
        FileSizeBytes = 1,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    /// <summary>Writes a tiny stub file and returns its full path.</summary>
    private string TempFile(string name)
    {
        var path = Path.Combine(_tmpDir.FullName, name);
        File.WriteAllBytes(path, new byte[] { 0x00 });
        return path;
    }

    // ── fakes ─────────────────────────────────────────────────────────────────
    private sealed class FakeCoverArtResolver(ResolvedCover? cover, Func<string, bool>? hasNoCover = null) : ICoverArtResolver
    {
        public bool HasNoCover(string audioFilePath) => hasNoCover?.Invoke(audioFilePath) ?? false;

        public bool ResolveCalled { get; private set; }

        public ResolvedCover? Resolve(string audioFilePath)
        {
            ResolveCalled = true;
            return cover;
        }

        public bool DirectoryHasCoverImage(string? directory) => false;
    }

    private sealed class FakeThumbnailService(ResolvedCover? thumb, ResolvedCover? cachedThumb = null) : ICoverThumbnailService
    {
        public int? LastRequestedSize { get; private set; }

        public string CacheDirectory => "/cache";

        public int ClampToBucket(int requestedSize) => requestedSize;

        public ResolvedCover? TryGetCachedThumbnail(string identityPath, int size) => cachedThumb;

        public Task<ResolvedCover?> GetThumbnailAsync(
            ResolvedCover source, string identityPath, int size, CancellationToken ct = default)
        {
            LastRequestedSize = size;
            return Task.FromResult(thumb);
        }

        public string? GetCachedPath(string identityPath, long identityStamp, int requestedSize) => null;

        public void Prewarm(ResolvedCover source, string identityPath) { }
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  StreamSong
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task StreamSong_UnknownId_Returns404()
    {
        await using var db = NewContext();
        // no songs added

        var result = await SongsEndpoints.StreamSong(999, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task StreamSong_SoftDeleted_Returns404()
    {
        await using var db = NewContext();
        var song = NewSong("/absent.mp3", "absent.mp3");
        song.DeletedAtUtc = DateTime.UtcNow;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task StreamSong_SourceFileExists_StreamsWithCorrectMime()
    {
        var sourcePath = TempFile("song.mp3");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        var streamResult = Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal("audio/mpeg", streamResult.ContentType);
        Assert.True(streamResult.EnableRangeProcessing);
        Assert.Equal(sourcePath, ((FileStream)streamResult.FileStream).Name);

        // Must close the stream before Dispose() tries to delete the temp dir.
        await streamResult.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamSong_SourceAbsent_DestinationExists_StreamsDestination()
    {
        var destPath = TempFile("song.flac");

        await using var db = NewContext();
        var song = NewSong("/nonexistent/source.flac", "song.flac");
        song.DestinationPath = destPath;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        var streamResult = Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal("audio/flac", streamResult.ContentType);
        Assert.True(streamResult.EnableRangeProcessing);
        Assert.Equal(destPath, ((FileStream)streamResult.FileStream).Name);

        await streamResult.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamSong_BothExist_PrefersDestination()
    {
        // The built copy carries the corrected tags + embedded cover/lyrics, so players must get
        // it over the raw source original.
        var sourcePath = TempFile("source.mp3");
        var destPath = TempFile("dest.mp3");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "source.mp3");
        song.DestinationPath = destPath;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        var streamResult = Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal(destPath, ((FileStream)streamResult.FileStream).Name);

        await streamResult.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamSong_BothPathsAbsent_Returns404()
    {
        await using var db = NewContext();
        var song = NewSong("/nonexistent/source.mp3", "song.mp3");
        song.DestinationPath = "/nonexistent/dest.mp3";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Theory]
    [InlineData(UserRole.Admin, true)]
    [InlineData(UserRole.Demo, true)]
    [InlineData(UserRole.Member, false)]
    public async Task StreamSong_MissingFile_NamesTheHostPathsOnlyToANonMember(UserRole role, bool named)
    {
        await using var db = NewContext();
        var song = NewSong("/nonexistent/source.mp3", "song.mp3");
        song.DestinationPath = "/nonexistent/dest.mp3";
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var caller = new CurrentUser(song.OwnerUserId, "caller@test.local", role, null);
        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(caller), new FakePcmDecoder(), CancellationToken.None);

        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
        var body = System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)result).Value);
        Assert.Equal(named, body.Contains("/nonexistent/source.mp3", StringComparison.Ordinal));
        Assert.Equal(named, body.Contains("/nonexistent/dest.mp3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StreamSong_UnknownExtension_UsesOctetStream()
    {
        var sourcePath = TempFile("audio.xyz");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "audio.xyz");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        var streamResult = Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal("application/octet-stream", streamResult.ContentType);

        await streamResult.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamSong_OpusFile_IsServedAsItIsWithTheOggMediaType()
    {
        // No ?format: the original bytes, never a conversion.
        var sourcePath = TempFile("song.opus");
        var decoder = new FakePcmDecoder();

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.opus");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, null, db, TestLibraryScope.For(TestUsers.OwnerId), decoder, CancellationToken.None);

        var streamResult = Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal("audio/ogg", streamResult.ContentType);
        Assert.Equal(sourcePath, ((FileStream)streamResult.FileStream).Name);
        Assert.Empty(decoder.Opened);

        await streamResult.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamSong_FormatWav_StreamsTheFileDecodedToItsFullLength()
    {
        var sourcePath = TempFile("song.opus");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.opus");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, "wav", db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(frames: 480_000), CancellationToken.None);

        var wav = Assert.IsType<WavStreamResult>(result);
        Assert.Equal(44 + 480_000 * 4, wav.Length);
    }

    [Fact]
    public async Task StreamSong_UnknownFormat_Returns400()
    {
        var sourcePath = TempFile("song.opus");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.opus");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, "flac", db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(), CancellationToken.None);

        Assert.Equal(400, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task StreamSong_FormatWav_UnreadableLength_Returns500WithoutNamingThePath()
    {
        // The same helper serves anonymous share links.
        var sourcePath = TempFile("song.opus");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.opus");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var result = await SongsEndpoints.StreamSong(song.Id, "wav", db, TestLibraryScope.For(TestUsers.OwnerId), new FakePcmDecoder(frames: null), CancellationToken.None);

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(500, problem.StatusCode);
        Assert.DoesNotContain(_tmpDir.FullName, problem.ProblemDetails.Detail);
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  GetSongCover
    // ══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task GetSongCover_UnknownId_Returns404()
    {
        await using var db = NewContext();
        var resolver = new FakeCoverArtResolver(null);
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(999, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task GetSongCover_SyntheticRow_Returns404_WithoutCallingResolver()
    {
        var sourcePath = TempFile("synth.mp3");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "synth.mp3");
        song.IsSynthetic = true;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(new ResolvedCover { FilePath = sourcePath, ContentType = "image/jpeg" });
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.False(resolver.ResolveCalled, "Resolver should NOT be called for synthetic rows.");
    }

    [Fact]
    public async Task GetSongCover_NoFileOnDisk_Returns404_WithoutCallingResolver()
    {
        await using var db = NewContext();
        var song = NewSong("/nonexistent/song.mp3", "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(new ResolvedCover { FilePath = "/some/cover.jpg", ContentType = "image/jpeg" });
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.False(resolver.ResolveCalled, "Resolver should NOT be called when the audio file is missing.");
    }

    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, false, true)] // the source could not be read, which proves nothing
    [InlineData(true, false, false, true)] // nor does an unreadable destination
    [InlineData(true, true, true, true)] // a music video's thumbnail may be back later
    public async Task GetSongCover_NothingFound_ClearsTheCoverFlag_OnlyWhenTheFilesProveIt(
        bool sourceHasNone, bool destinationHasNone, bool hasVideo, bool flagAfter)
    {
        await using var db = NewContext();
        var source = TempFile("source.flac");
        var destination = TempFile("destination.flac");
        var song = NewSong(source, "source.flac");
        song.HasCoverArt = true;
        song.DestinationPath = destination;
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        if (hasVideo)
        {
            db.SongMusicVideos.Add(new SongMusicVideo { SongId = song.Id, FilePath = "/away/video.mp4" });
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        var resolver = new FakeCoverArtResolver(null, path => path == source ? sourceHasNone : destinationHasNone);

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, new FakeThumbnailService(null), new CoverResolutionCache(), new DefaultHttpContext(), null, null, CancellationToken.None);

        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(flagAfter, (await db.Songs.IgnoreQueryFilters().AsNoTracking().SingleAsync()).HasCoverArt);
    }

    [Fact]
    public async Task GetSongCover_MatchingVersion_IsCachedImmutably_AndAStaleOneIsNot()
    {
        var sourcePath = TempFile("song.mp3");
        var coverPath = TempFile("cover.jpg");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        song.HasCoverArt = true;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(new ResolvedCover { FilePath = coverPath, ContentType = "image/jpeg" });
        var cache = new CoverResolutionCache();
        var current = CoverVersionStamp.ForSong(song);

        var matching = new DefaultHttpContext();
        await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, new FakeThumbnailService(null), cache, matching, null, current, CancellationToken.None);
        Assert.Equal(CoverVersionStamp.ImmutableCacheControl, matching.Response.Headers.CacheControl.ToString());

        var stale = new DefaultHttpContext();
        await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, new FakeThumbnailService(null), cache, stale, null, "000000000000", CancellationToken.None);
        Assert.DoesNotContain("immutable", stale.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void CoverVersion_MovesWhenACoverIsWrittenIntoTheFolder()
    {
        // A replaced cover.jpg changes no other column; without CoverUpdatedAtUtc the URL would
        // stay the same and browsers would keep the old image.
        var song = NewSong("/src/a.mp3", "a.mp3");
        song.HasCoverArt = true;
        var before = CoverVersionStamp.ForSong(song);

        song.CoverUpdatedAtUtc = DateTime.UtcNow;

        Assert.NotEqual(before, CoverVersionStamp.ForSong(song));
    }

    [Fact]
    public async Task GetSongCover_CachedResolutionOfAnotherRowVersion_IsResolvedAgain()
    {
        // The row moved (rebuilt into another folder): the warm entry still points at the old
        // folder's cover, whose file is untouched, so only its version can tell it is stale.
        var sourcePath = TempFile("song.mp3");
        var oldCover = TempFile("old.jpg");
        var newCover = TempFile("new.jpg");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        song.HasCoverArt = true;
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cache = new CoverResolutionCache();
        await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId),
            new FakeCoverArtResolver(new ResolvedCover { FilePath = oldCover, ContentType = "image/jpeg" }),
            new FakeThumbnailService(null), cache, new DefaultHttpContext(), null, null, CancellationToken.None);

        song.CoverUpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(new ResolvedCover { FilePath = newCover, ContentType = "image/jpeg" });
        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId),
            resolver, new FakeThumbnailService(null), cache, new DefaultHttpContext(), null,
            CoverVersionStamp.ForSong(song), CancellationToken.None);

        Assert.True(resolver.ResolveCalled);
        Assert.Equal(newCover, Assert.IsType<PhysicalFileHttpResult>(result).FileName);
    }

    [Fact]
    public async Task GetSongCover_ResolverReturnsNull_Returns404()
    {
        var sourcePath = TempFile("song.mp3");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(null);
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(404, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.True(resolver.ResolveCalled);
    }

    [Fact]
    public async Task GetSongCover_NoRealArt_FallsBackToMusicVideoThumbnail()
    {
        var sourcePath = TempFile("song.mp3");
        var videoPath = TempFile("clip.mp4");
        var thumbnailPath = TempFile("clip.jpg"); // sibling <stem>.jpg convention

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        db.SongMusicVideos.Add(new SongMusicVideo
        {
            SongId = song.Id,
            FilePath = videoPath,
            Status = MusicVideoStatus.Ready,
            FetchedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(null); // no folder/embedded art anywhere
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        var file = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(thumbnailPath, file.FileName);
        Assert.Equal("image/jpeg", file.ContentType);
    }

    [Fact]
    public async Task GetSongCover_RealArtWins_OverMusicVideoThumbnail()
    {
        var sourcePath = TempFile("song.mp3");
        var coverPath = TempFile("cover.jpg");
        var videoPath = TempFile("clip.mp4");
        TempFile("clip.jpg");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();
        db.SongMusicVideos.Add(new SongMusicVideo
        {
            SongId = song.Id,
            FilePath = videoPath,
            Status = MusicVideoStatus.Ready,
            FetchedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var resolver = new FakeCoverArtResolver(new ResolvedCover { FilePath = coverPath, ContentType = "image/jpeg" });
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        var file = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(coverPath, file.FileName);
    }

    [Fact]
    public async Task GetSongCover_FileCover_NoSize_ReturnsPhysicalFile_WithShortCache()
    {
        var sourcePath = TempFile("song.mp3");
        var coverPath = TempFile("cover.jpg");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cover = new ResolvedCover { FilePath = coverPath, ContentType = "image/jpeg" };
        var resolver = new FakeCoverArtResolver(cover);
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        var fileResult = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(coverPath, fileResult.FileName);
        Assert.Equal("private, max-age=86400", http.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task GetSongCover_BytesCover_NoSize_ReturnsFileContent_WithShortCache()
    {
        var sourcePath = TempFile("song.mp3");
        var coverBytes = new byte[] { 0xFF, 0xD8, 0xFF }; // JPEG magic bytes

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cover = new ResolvedCover { Bytes = coverBytes, ContentType = "image/jpeg" };
        var resolver = new FakeCoverArtResolver(cover);
        var thumbs = new FakeThumbnailService(null);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, null, null, CancellationToken.None);

        var bytesResult = Assert.IsType<FileContentHttpResult>(result);
        Assert.Equal(coverBytes, bytesResult.FileContents.ToArray());
        Assert.Equal("private, max-age=86400", http.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task GetSongCover_WithSize_ThumbServiceReturnsFile_ReturnsThumbWithLongCache()
    {
        var sourcePath = TempFile("song.mp3");
        var thumbPath = TempFile("thumb.webp");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cover = new ResolvedCover { FilePath = thumbPath, ContentType = "image/jpeg" };
        var thumb = new ResolvedCover { FilePath = thumbPath, ContentType = "image/webp" };
        var resolver = new FakeCoverArtResolver(cover);
        var thumbs = new FakeThumbnailService(thumb);
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, 256, null, CancellationToken.None);

        var fileResult = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(thumbPath, fileResult.FileName);
        Assert.Equal("private, max-age=604800", http.Response.Headers.CacheControl.ToString());
        Assert.Equal(256, thumbs.LastRequestedSize);
    }

    [Fact]
    public async Task GetSongCover_WithSize_ThumbServiceReturnsNull_FallsBackToOriginalWithShortCache()
    {
        var sourcePath = TempFile("song.mp3");
        var coverPath = TempFile("cover.jpg");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cover = new ResolvedCover { FilePath = coverPath, ContentType = "image/jpeg" };
        var resolver = new FakeCoverArtResolver(cover);
        var thumbs = new FakeThumbnailService(null); // thumbnailing fails
        var http = new DefaultHttpContext();
        var cache = new CoverResolutionCache();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, cache, http, 256, null, CancellationToken.None);

        var fileResult = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(coverPath, fileResult.FileName);
        Assert.Equal("private, max-age=86400", http.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task GetSongCover_WithSize_CachedThumbnailHit_SkipsCoverArtResolve()
    {
        var sourcePath = TempFile("song.mp3");
        var thumbPath = TempFile("cached-thumb.webp");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var cached = new ResolvedCover { FilePath = thumbPath, ContentType = "image/webp" };
        var resolver = new FakeCoverArtResolver(new ResolvedCover { FilePath = thumbPath, ContentType = "image/jpeg" });
        var thumbs = new FakeThumbnailService(thumb: null, cachedThumb: cached);
        var http = new DefaultHttpContext();

        var result = await SongsEndpoints.GetSongCover(song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, new CoverResolutionCache(), http, 256, null, CancellationToken.None);

        var fileResult = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(thumbPath, fileResult.FileName);
        Assert.Equal("private, max-age=604800", http.Response.Headers.CacheControl.ToString());
        Assert.False(resolver.ResolveCalled, "A warm thumbnail cache hit must not parse the audio file via TagLib.");
    }

    [Fact]
    public async Task GetSongCover_WithSize_ColdMissWithoutFolderArt_ScansFolderOnceAndUsesResolveEmbeddedCover()
    {
        var sourcePath = TempFile("song.mp3");
        var thumbPath = TempFile("generated-thumb.webp");
        var embeddedCover = new ResolvedCover { Bytes = [0x89, 0x50, 0x4E, 0x47], ContentType = "image/png" };

        await using var db = NewContext();
        var song = NewSong(sourcePath, "song.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var resolver = new TrackingCoverArtResolver(folderCover: null, embeddedCover: embeddedCover);
        var thumbs = new FakeThumbnailService(thumb: new ResolvedCover { FilePath = thumbPath, ContentType = "image/webp" });
        var http = new DefaultHttpContext();

        var result = await SongsEndpoints.GetSongCover(
            song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, new CoverResolutionCache(), http, 256, null, CancellationToken.None);

        var fileResult = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.Equal(thumbPath, fileResult.FileName);
        Assert.Equal(1, resolver.ResolveFolderCoverCalls);
        Assert.Equal(1, resolver.ResolveEmbeddedCoverCalls);
        Assert.Equal(0, resolver.ResolveCalls);
    }

    [Fact]
    public async Task GetSongCover_CancelledWhileWaitingOnIoGate_ExitsBeforeTouchingResolver()
    {
        var sourcePath = TempFile("gated.mp3");

        await using var db = NewContext();
        var song = NewSong(sourcePath, "gated.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var resolver = new TrackingCoverArtResolver(
            folderCover: new ResolvedCover { FilePath = TempFile("cover.jpg"), ContentType = "image/jpeg" },
            embeddedCover: null);
        var thumbs = new FakeThumbnailService(null);

        using var cts = new CancellationTokenSource();
        var http = new DefaultHttpContext { RequestAborted = cts.Token };

        // Saturate every slot of the bounded I/O gate so the request queues at WaitAsync(ct).
        var held = 0;
        try
        {
            for (var i = 0; i < SongsEndpoints.MaxCoverIoConcurrency; i++)
            {
                await SongsEndpoints.CoverIoGate.WaitAsync();
                held++;
            }

            var pending = SongsEndpoints.GetSongCover(
                song.Id, db, TestLibraryScope.For(TestUsers.OwnerId), resolver, thumbs, new CoverResolutionCache(), http, 256, null, CancellationToken.None);

            // Cancel while queued on the gate; the request must abort without invoking the resolver.
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, resolver.ResolveFolderCoverCalls);
            Assert.Equal(0, resolver.ResolveEmbeddedCoverCalls);
            Assert.Equal(0, resolver.ResolveCalls);
        }
        finally
        {
            if (held > 0)
                SongsEndpoints.CoverIoGate.Release(held);
        }
    }

    private sealed class TrackingCoverArtResolver(ResolvedCover? folderCover, ResolvedCover? embeddedCover) : ICoverArtResolver
    {
        public int ResolveCalls { get; private set; }
        public int ResolveFolderCoverCalls { get; private set; }
        public int ResolveEmbeddedCoverCalls { get; private set; }

        public ResolvedCover? Resolve(string audioFilePath)
        {
            ResolveCalls++;
            return folderCover ?? embeddedCover;
        }

        public ResolvedCover? ResolveFolderCover(string audioFilePath)
        {
            ResolveFolderCoverCalls++;
            return folderCover;
        }

        public ResolvedCover? ResolveEmbeddedCover(string audioFilePath)
        {
            ResolveEmbeddedCoverCalls++;
            return embeddedCover;
        }

        public bool DirectoryHasCoverImage(string? directory) => folderCover is not null;
    }
}
