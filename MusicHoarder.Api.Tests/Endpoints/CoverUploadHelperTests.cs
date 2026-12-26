using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Endpoints;

public class CoverUploadHelperTests
{
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    [Fact]
    public async Task ReadMultipartFormAsync_rejects_content_length_over_limit_with_413()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = "multipart/form-data; boundary=----test";
        ctx.Request.ContentLength = CoverUploadHelper.MaxCoverUploadBytes + 1024 * 64 + 1;

        var (form, error) = await CoverUploadHelper.ReadMultipartFormAsync(ctx.Request, default);

        Assert.Null(form);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(error);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
    }

    [Fact]
    public async Task ReadMultipartFormAsync_rejects_non_form_content_type_with_400()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = "application/json";

        var (form, error) = await CoverUploadHelper.ReadMultipartFormAsync(ctx.Request, default);

        Assert.Null(form);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(error);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
    }

    [Fact]
    public async Task ReadMultipartFormAsync_updates_writable_body_size_feature_and_skips_readonly()
    {
        var writable = new FakeBodySizeFeature { IsReadOnly = false, MaxRequestBodySize = 1024 };
        var ctx1 = new DefaultHttpContext();
        ctx1.Features.Set<IHttpMaxRequestBodySizeFeature>(writable);
        ctx1.Request.ContentType = "multipart/form-data; boundary=----test";
        ctx1.Request.Form = new FormCollection(new Dictionary<string, StringValues>());

        var (form1, error1) = await CoverUploadHelper.ReadMultipartFormAsync(ctx1.Request, default);

        Assert.NotNull(form1);
        Assert.Null(error1);
        Assert.Equal(CoverUploadHelper.MaxCoverUploadBytes + 1024 * 64, writable.MaxRequestBodySize);

        var readOnly = new FakeBodySizeFeature { IsReadOnly = true, MaxRequestBodySize = 1024 };
        var ctx2 = new DefaultHttpContext();
        ctx2.Features.Set<IHttpMaxRequestBodySizeFeature>(readOnly);
        ctx2.Request.ContentType = "multipart/form-data; boundary=----test";
        ctx2.Request.Form = new FormCollection(new Dictionary<string, StringValues>());

        var (form2, error2) = await CoverUploadHelper.ReadMultipartFormAsync(ctx2.Request, default);

        Assert.NotNull(form2);
        Assert.Null(error2);
        Assert.Equal(1024, readOnly.MaxRequestBodySize);
    }

    [Fact]
    public async Task ReadMultipartFormAsync_maps_invalid_data_and_bad_http_request_to_413()
    {
        // Missing multipart boundary triggers InvalidDataException in FormFeature.ReadFormAsync.
        var missingBoundaryCtx = new DefaultHttpContext();
        missingBoundaryCtx.Request.ContentType = "multipart/form-data";

        var (form1, error1) = await CoverUploadHelper.ReadMultipartFormAsync(missingBoundaryCtx.Request, default);

        Assert.Null(form1);
        Assert.Equal(
            StatusCodes.Status413PayloadTooLarge,
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(error1).StatusCode);

        // Oversized multipart body exceeding MultipartBodyLengthLimit triggers InvalidDataException.
        var boundary = "----testboundary";
        var oversizedBody = $"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.png\"\r\n\r\n"
            + new string('A', CoverUploadHelper.MaxCoverUploadBytes + 1024 * 64 + 1024)
            + $"\r\n--{boundary}--\r\n";
        var oversizedCtx = new DefaultHttpContext();
        oversizedCtx.Request.ContentType = $"multipart/form-data; boundary={boundary}";
        oversizedCtx.Request.Body = new MemoryStream(Encoding.ASCII.GetBytes(oversizedBody));

        var (form2, error2) = await CoverUploadHelper.ReadMultipartFormAsync(oversizedCtx.Request, default);

        Assert.Null(form2);
        Assert.Equal(
            StatusCodes.Status413PayloadTooLarge,
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(error2).StatusCode);
    }

    [Fact]
    public async Task ReadAndValidateImageAsync_rejects_missing_or_zero_length_file_with_400()
    {
        var emptyForm = new FormCollection(new Dictionary<string, StringValues>());
        var (image1, error1) = await CoverUploadHelper.ReadAndValidateImageAsync(emptyForm, default);
        Assert.Null(image1);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(error1).StatusCode);

        var zeroFile = new FormFile(new MemoryStream([]), 0, 0, "file", "empty.png");
        var zeroForm = new FormCollection(new Dictionary<string, StringValues>(), new FormFileCollection { zeroFile });
        var (image2, error2) = await CoverUploadHelper.ReadAndValidateImageAsync(zeroForm, default);
        Assert.Null(image2);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(error2).StatusCode);
    }

    [Fact]
    public async Task ReadAndValidateImageAsync_falls_back_to_first_file_when_field_is_not_named_file()
    {
        var formFile = new FormFile(new MemoryStream(JpegBytes), 0, JpegBytes.Length, "cover", "art.jpg");
        var form = new FormCollection(new Dictionary<string, StringValues>(), new FormFileCollection { formFile });

        var (image, error) = await CoverUploadHelper.ReadAndValidateImageAsync(form, default);

        Assert.Null(error);
        Assert.NotNull(image);
        Assert.Equal("image/jpeg", image.ContentType);
        Assert.Equal(JpegBytes, image.Bytes);
    }

    [Fact]
    public async Task ReadAndValidateImageAsync_rejects_stream_exceeding_cap_even_when_declared_length_is_small()
    {
        var oversized = new byte[CoverUploadHelper.MaxCoverUploadBytes + 1];
        PngBytes.CopyTo(oversized, 0);
        // Declared length is small, but the underlying stream yields > 10 MB.
        var lyingFile = new MisreportedLengthFormFile(oversized, declaredLength: 1024);
        var form = new FormCollection(new Dictionary<string, StringValues>(), new FormFileCollection { lyingFile });

        var (image, error) = await CoverUploadHelper.ReadAndValidateImageAsync(form, default);

        Assert.Null(image);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(error);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
    }

    [Fact]
    public async Task ReadAndValidateImageAsync_rejects_empty_stream_even_when_declared_length_is_nonzero()
    {
        var lyingFile = new MisreportedLengthFormFile([], declaredLength: 100);
        var form = new FormCollection(new Dictionary<string, StringValues>(), new FormFileCollection { lyingFile });

        var (image, error) = await CoverUploadHelper.ReadAndValidateImageAsync(form, default);

        Assert.Null(image);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(error);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
    }

    [Fact]
    public async Task ReadAndValidateImageAsync_rejects_unsupported_image_bytes_with_400()
    {
        var nonImage = Encoding.UTF8.GetBytes("<html>not an image</html>");
        var formFile = new FormFile(new MemoryStream(nonImage), 0, nonImage.Length, "file", "evil.jpg");
        var form = new FormCollection(new Dictionary<string, StringValues>(), new FormFileCollection { formFile });

        var (image, error) = await CoverUploadHelper.ReadAndValidateImageAsync(form, default);

        Assert.Null(image);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(error);
        Assert.Equal(StatusCodes.Status400BadRequest, status.StatusCode);
    }

    [Fact]
    public async Task RecordManualCoverWriteAsync_flags_folder_clears_stale_attempt_and_stages_audit_event()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase($"cover-bookkeeping-{Guid.NewGuid():N}")
            .Options;
        await using var db = new MusicHoarderDbContext(options);

        var folder = "/dest/Artist/Album";
        var now = DateTime.UtcNow;
        var song = new SongMetadata
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SourcePath = "/source/01.flac",
            DestinationPath = $"{folder}/01.flac",
            FileName = "01.flac",
            Extension = ".flac",
            FileSizeBytes = 1024,
            AlbumArtist = "Artist",
            Album = "Album",
            LastModifiedUtc = now,
            IndexedAtUtc = now,
            HasCoverArt = false,
        };
        db.Songs.Add(song);
        db.AlbumCoverFetchAttempts.Add(new AlbumCoverFetchAttempt
        {
            AlbumFolder = folder,
            Status = AlbumCoverFetchStatus.NotFound,
            AttemptCount = 1,
            LastAttemptAtUtc = now.AddDays(-1),
        });
        await db.SaveChangesAsync();

        var runId = Guid.NewGuid();
        var writtenAtUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        await DestinationCoverFlagger.RecordManualCoverWriteAsync(db, folder, '/', song, runId, writtenAtUtc, default);
        await db.SaveChangesAsync();

        var savedSong = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == song.Id);
        Assert.True(savedSong.HasCoverArt);
        Assert.NotNull(savedSong.CoverUpdatedAtUtc);
        Assert.Empty(await db.AlbumCoverFetchAttempts.AsNoTracking().ToListAsync());

        var evt = await db.LibraryWriteEvents.AsNoTracking().SingleAsync();
        Assert.Equal(song.OwnerUserId, evt.OwnerUserId);
        Assert.Equal(runId, evt.RunId);
        Assert.Equal(song.Id, evt.SongId);
        Assert.Equal(LibraryWriteEventKind.AlbumCoverWritten, evt.Kind);
        Assert.Equal(writtenAtUtc, evt.WrittenAtUtc);
        Assert.Equal(folder, evt.AlbumFolder);
        Assert.Equal("Artist", evt.AlbumArtist);
        Assert.Equal("Album", evt.Album);
        Assert.Equal("Cover", evt.FieldName);
        Assert.Equal("manual", evt.NewValue);
    }

    private sealed class FakeBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; init; }
        public long? MaxRequestBodySize { get; set; }
    }

    private sealed class MisreportedLengthFormFile(byte[] actualBytes, long declaredLength) : IFormFile
    {
        public string ContentType => "image/png";
        public string ContentDisposition => string.Empty;
        public IHeaderDictionary Headers { get; } = new HeaderDictionary();
        public long Length => declaredLength;
        public string Name => "file";
        public string FileName => "cover.png";

        public Stream OpenReadStream() => new MemoryStream(actualBytes, writable: false);

        public void CopyTo(Stream target) => OpenReadStream().CopyTo(target);

        public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default) =>
            OpenReadStream().CopyToAsync(target, cancellationToken);
    }
}
