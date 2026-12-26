using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Sharing;

namespace MusicHoarder.Api.Tests.Audio;

public sealed class CastStreamEndpointsTests : IDisposable
{
    private readonly DirectoryInfo _tmpDir = Directory.CreateTempSubdirectory("mh-cast-test-");
    private readonly InMemoryDatabaseRoot _dbRoot = new();

    public void Dispose()
    {
        try { _tmpDir.Delete(recursive: true); }
        catch { /* best-effort */ }
    }

    private MusicHoarderDbContext NewContext(Guid? userId = null)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"cast-tests-{Guid.NewGuid():N}", _dbRoot)
            .EnableServiceProviderCaching(false)
            .Options;
        var accessor = userId is { } id
            ? new TestCurrentUserAccessor(new CurrentUser(id, "owner@test.local", UserRole.Admin, "Owner", CapabilityDefaults.All))
            : new TestCurrentUserAccessor(null);
        return new MusicHoarderDbContext(options, accessor);
    }

    private string TempFile(string name, byte[]? bytes = null)
    {
        var path = Path.Combine(_tmpDir.FullName, name);
        File.WriteAllBytes(path, bytes ?? [0x49, 0x44, 0x33, 0x03, 0x00]);
        return path;
    }

    private static SongMetadata NewSong(string path, string fileName, Guid? ownerId = null) => new()
    {
        OwnerUserId = ownerId ?? TestUsers.OwnerId,
        SourcePath = path,
        FileName = fileName,
        Extension = Path.GetExtension(fileName),
        FileSizeBytes = 5,
        HasCoverArt = true,
        LastModifiedUtc = DateTime.UtcNow,
        IndexedAtUtc = DateTime.UtcNow,
    };

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class RecordingTranscodeCache(string transcodedFilePath) : ITranscodeCacheService
    {
        public StreamFormat? LastFormat { get; private set; }
        public int? LastBitrate { get; private set; }

        public Task<TranscodeResult> GetOrTranscodeAsync(
            string sourcePath,
            StreamFormat format,
            int bitrate,
            DecodePool pool,
            CancellationToken ct)
        {
            LastFormat = format;
            LastBitrate = bitrate;
            return Task.FromResult(new TranscodeResult(
                TranscodeOutcome.Ok,
                transcodedFilePath,
                StreamFormats.ContentTypeFor(format),
                "\"cast-etag\""));
        }
    }

    [Fact]
    public void Token_ExpiresAfter15Minutes_AndRejectsTampering()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var service = new CastStreamTokenService(new EphemeralDataProtectionProvider(), clock);

        var (token, expiresAt) = service.IssueToken(42, TestUsers.OwnerId, CastTokenKind.Stream);
        Assert.Equal(clock.GetUtcNow().AddMinutes(15), expiresAt);

        var valid = service.ValidateToken(token, 42, CastTokenKind.Stream);
        Assert.Equal(CastTokenValidationStatus.Valid, valid.Status);
        Assert.Equal(TestUsers.OwnerId, valid.Payload?.UserId);

        // Wrong song ID -> Forbidden (403)
        var wrongSong = service.ValidateToken(token, 99, CastTokenKind.Stream);
        Assert.Equal(CastTokenValidationStatus.Forbidden, wrongSong.Status);

        // Wrong kind (stream token used on cover) -> Forbidden (403)
        var wrongKind = service.ValidateToken(token, 42, CastTokenKind.Cover);
        Assert.Equal(CastTokenValidationStatus.Forbidden, wrongKind.Status);

        // Tampered token -> InvalidOrExpired (401)
        var tampered = service.ValidateToken(token[..^2] + "XX", 42, CastTokenKind.Stream);
        Assert.Equal(CastTokenValidationStatus.InvalidOrExpired, tampered.Status);

        // Advance past 15-minute TTL -> InvalidOrExpired (401)
        clock.Advance(TimeSpan.FromMinutes(15));
        var expired = service.ValidateToken(token, 42, CastTokenKind.Stream);
        Assert.Equal(CastTokenValidationStatus.InvalidOrExpired, expired.Status);
    }

    [Fact]
    public async Task GetCastStreamToken_And_StreamCastSong_WorkWithoutCookies()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var castTokens = new CastStreamTokenService(new EphemeralDataProtectionProvider(), clock);

        await using var db = NewContext(TestUsers.OwnerId);
        var song = NewSong(TempFile("track.mp3"), "track.mp3");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext();
        var issueResult = await SongsEndpoints.GetCastStreamToken(
            song.Id,
            db,
            TestLibraryScope.For(TestUsers.OwnerId),
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            castTokens,
            http,
            CancellationToken.None);

        var ok = Assert.IsType<Ok<SongsEndpoints.CastStreamTokenResponse>>(issueResult);
        Assert.NotNull(ok.Value);
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Equal("audio/mpeg", ok.Value.ContentType);
        Assert.False(ok.Value.Transcoded);
        Assert.NotNull(ok.Value.CoverUrl);

        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://example.test" + ok.Value.StreamUrl).Query);
        var token = query["token"].ToString();
        Assert.False(string.IsNullOrEmpty(token));

        // Anonymous request (no current user cookie) succeeds with valid signed token
        var streamResult = await SongsEndpoints.StreamCastSong(
            song.Id,
            token,
            db,
            TestLibraryScope.For(Guid.Empty),
            castTokens,
            new FakePcmDecoder(),
            CancellationToken.None);

        var fileStream = Assert.IsType<FileStreamHttpResult>(streamResult);
        Assert.Equal("audio/mpeg", fileStream.ContentType);
        await fileStream.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamCastSong_TranscodesWmaThroughTranscodePipeline()
    {
        var castTokens = new CastStreamTokenService(new EphemeralDataProtectionProvider());
        await using var db = NewContext(TestUsers.OwnerId);
        var wmaPath = TempFile("legacy.wma");
        var transcodedPath = TempFile("legacy-transcoded.mp3");
        var song = NewSong(wmaPath, "legacy.wma");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext();
        var issueResult = await SongsEndpoints.GetCastStreamToken(
            song.Id,
            db,
            TestLibraryScope.For(TestUsers.OwnerId),
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            castTokens,
            http,
            CancellationToken.None);

        var ok = Assert.IsType<Ok<SongsEndpoints.CastStreamTokenResponse>>(issueResult);
        Assert.True(ok.Value!.Transcoded);
        Assert.Equal("audio/mpeg", ok.Value.ContentType);

        var token = Microsoft.AspNetCore.WebUtilities.QueryHelpers
            .ParseQuery(new Uri("https://example.test" + ok.Value.StreamUrl).Query)["token"].ToString();
        var transcodeCache = new RecordingTranscodeCache(transcodedPath);

        var streamResult = await SongsEndpoints.StreamCastSong(
            song.Id,
            token,
            db,
            TestLibraryScope.For(Guid.Empty),
            castTokens,
            new FakePcmDecoder(),
            CancellationToken.None,
            transcodeCache: transcodeCache);

        var fileStream = Assert.IsType<FileStreamHttpResult>(streamResult);
        Assert.Equal("audio/mpeg", fileStream.ContentType);
        Assert.Equal(StreamFormat.Mp3, transcodeCache.LastFormat);
        Assert.Equal(CastStreamTokenService.TranscodeBitrateKbps, transcodeCache.LastBitrate);
        await fileStream.FileStream.DisposeAsync();
    }

    [Fact]
    public async Task StreamCastSong_ExpiredOrTamperedToken_Returns401_AndWrongSongReturns403()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var castTokens = new CastStreamTokenService(new EphemeralDataProtectionProvider(), clock);

        await using var db = NewContext(TestUsers.OwnerId);
        var song = NewSong(TempFile("track.flac"), "track.flac");
        db.Songs.Add(song);
        await db.SaveChangesAsync();

        var (token, _) = castTokens.IssueToken(song.Id, TestUsers.OwnerId, CastTokenKind.Stream);

        // Tampered -> 401
        var tamperedResult = await SongsEndpoints.StreamCastSong(
            song.Id, token + "tamper", db, TestLibraryScope.For(Guid.Empty), castTokens, new FakePcmDecoder(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)tamperedResult).StatusCode);

        // Wrong song ID -> 403
        var wrongSongResult = await SongsEndpoints.StreamCastSong(
            song.Id + 1, token, db, TestLibraryScope.For(Guid.Empty), castTokens, new FakePcmDecoder(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)wrongSongResult).StatusCode);

        // Expired -> 401
        clock.Advance(TimeSpan.FromMinutes(16));
        var expiredResult = await SongsEndpoints.StreamCastSong(
            song.Id, token, db, TestLibraryScope.For(Guid.Empty), castTokens, new FakePcmDecoder(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)expiredResult).StatusCode);
    }
}
