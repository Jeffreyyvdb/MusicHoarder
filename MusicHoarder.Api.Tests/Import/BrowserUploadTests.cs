using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Scanner;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Import;

public sealed class BrowserUploadTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mh-browser-upload-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { /* best effort */ }
        }
    }

    [Theory]
    [InlineData("track.mp3", ".mp3")]
    [InlineData("01 - Midnight City.FLAC", ".flac")]
    [InlineData("live.wav", ".wav")]
    [InlineData("song.m4a", ".m4a")]
    [InlineData("track.ogg", ".ogg")]
    [InlineData("legacy.wma", ".wma")]
    [InlineData("radio.aac", ".aac")]
    [InlineData("stream.opus", ".opus")]
    [InlineData("master.aiff", ".aiff")]
    public void NormalizeExtension_AcceptsAllSupportedAudioFormats(string fileName, string expected)
    {
        Assert.Equal(expected, BrowserUploadService.NormalizeExtension(fileName));
    }

    [Theory]
    [InlineData("cover.jpg")]
    [InlineData("notes.txt")]
    [InlineData("archive.zip")]
    [InlineData("script.exe")]
    [InlineData("noextension")]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeExtension_RejectsUnsupportedFormats(string fileName)
    {
        Assert.Null(BrowserUploadService.NormalizeExtension(fileName));
    }

    [Theory]
    [InlineData("../../etc/passwd.flac", "passwd")]
    [InlineData(@"..\..\Windows\System32\evil.mp3", "evil")]
    [InlineData("...flac", "track")]
    [InlineData(".flac", "track")]
    [InlineData("01 - Reunion.flac", "01 - Reunion")]
    public void SanitizeStem_StripsTraversalAndProducesSafeSingleSegment(string rawFileName, string expected)
    {
        Assert.Equal(expected, BrowserUploadService.SanitizeStem(rawFileName));
    }

    [Fact]
    public void ResolvedUploadDirectory_DefaultsUnderDownloadDirectoryAndHonorsOverride()
    {
        var empty = new MusicEnricherOptions();
        Assert.Equal(string.Empty, empty.ResolvedUploadDirectory);

        var withDownload = new MusicEnricherOptions { DownloadDirectory = "/mnt/downloads" };
        Assert.Equal(Path.Combine("/mnt/downloads", "uploads"), withDownload.ResolvedUploadDirectory);

        var withOverride = new MusicEnricherOptions
        {
            DownloadDirectory = "/mnt/downloads",
            UploadDirectory = "/mnt/custom-uploads",
        };
        Assert.Equal("/mnt/custom-uploads", withOverride.ResolvedUploadDirectory);
    }

    [Fact]
    public async Task StageAndTriggerScanAsync_WritesAtomicallyThroughIncomingAndTriggersForceCascadeScan()
    {
        var downloadDir = Path.Combine(_tempRoot, "downloads");
        var opts = new MusicEnricherOptions { DownloadDirectory = downloadDir };
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        var payload = "fake-flac-audio-bytes"u8.ToArray();
        await using var stream = new MemoryStream(payload);

        var result = await service.StageAndTriggerScanAsync("../../01 - Midnight City.flac", stream, CancellationToken.None);

        Assert.Equal("01 - Midnight City.flac", result.FileName);
        Assert.EndsWith(".flac", result.StoredFileName, StringComparison.Ordinal);
        Assert.StartsWith("01 - Midnight City [", result.StoredFileName, StringComparison.Ordinal);
        Assert.Equal(payload.Length, result.SizeBytes);
        Assert.True(result.ScanTriggered);
        Assert.NotNull(result.ScanJobId);

        // File is in the uploads root with exact contents; nothing remains in .incoming/.
        Assert.True(File.Exists(result.StoredPath));
        Assert.Equal(Path.GetFullPath(opts.ResolvedUploadDirectory), Path.GetDirectoryName(result.StoredPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(result.StoredPath));

        var incomingDir = Path.Combine(opts.ResolvedUploadDirectory, BrowserUploadService.IncomingSubdir);
        Assert.True(Directory.Exists(incomingDir));
        Assert.Empty(Directory.GetFiles(incomingDir));

        // Scan job was triggered and marked with ForcePipelineCascade.
        Assert.True(jobManager.ScanTriggers.TryRead(out var queuedJobId));
        Assert.Equal(result.ScanJobId, queuedJobId);
        Assert.True(jobManager.ConsumeForcePipelineCascade(queuedJobId));
    }

    [Fact]
    public async Task StageAndTriggerScanAsync_RespectsPausedScanStep()
    {
        var uploadDir = Path.Combine(_tempRoot, "uploads");
        var opts = new MusicEnricherOptions { UploadDirectory = uploadDir };
        var jobManager = new JobManager();
        jobManager.PauseStep(JobType.Scan);
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        await using var stream = new MemoryStream("paused-scan-audio"u8.ToArray());

        var result = await service.StageAndTriggerScanAsync("paused.flac", stream, CancellationToken.None);

        Assert.True(File.Exists(result.StoredPath));
        Assert.False(result.ScanTriggered);
        Assert.Null(result.ScanJobId);
        Assert.True(jobManager.IsStepPaused(JobType.Scan));
        Assert.False(jobManager.ScanTriggers.TryRead(out _));
    }

    [Fact]
    public async Task StageAndTriggerScanAsync_GeneratesCollisionSafePathsForDuplicateFilenames()
    {
        var uploadDir = Path.Combine(_tempRoot, "uploads");
        var opts = new MusicEnricherOptions { UploadDirectory = uploadDir };
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        await using var s1 = new MemoryStream("first"u8.ToArray());
        await using var s2 = new MemoryStream("second"u8.ToArray());

        var r1 = await service.StageAndTriggerScanAsync("same.mp3", s1, CancellationToken.None);
        var r2 = await service.StageAndTriggerScanAsync("same.mp3", s2, CancellationToken.None);

        Assert.NotEqual(r1.StoredPath, r2.StoredPath);
        Assert.Equal("first", await File.ReadAllTextAsync(r1.StoredPath));
        Assert.Equal("second", await File.ReadAllTextAsync(r2.StoredPath));
    }

    [Fact]
    public async Task StageAndTriggerScanAsync_CleansUpIncomingTempFileWhenStreamFails()
    {
        var uploadDir = Path.Combine(_tempRoot, "uploads");
        var opts = new MusicEnricherOptions { UploadDirectory = uploadDir };
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        await using var failing = new FailingStream();

        await Assert.ThrowsAsync<BrowserUploadException>(() =>
            service.StageAndTriggerScanAsync("broken.flac", failing, CancellationToken.None));

        var incomingDir = Path.Combine(uploadDir, BrowserUploadService.IncomingSubdir);
        Assert.Empty(Directory.GetFiles(incomingDir));
        Assert.Empty(Directory.GetFiles(uploadDir));
    }

    [Fact]
    public void ResolveScanRoots_RegistersUploadsRootAheadOfSourceDirectoryAndDeduplicates()
    {
        var sourceDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "source")).FullName;
        var downloadDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "downloads")).FullName;
        var uploadDir = Directory.CreateDirectory(Path.Combine(downloadDir, "uploads")).FullName;

        var enricherOptions = new MusicEnricherOptions
        {
            SourceDirectory = sourceDir,
            DownloadDirectory = downloadDir,
        };
        var syncOptions = new SyncOptions();

        var roots = ScannerBackgroundService.ResolveScanRoots(enricherOptions, syncOptions, sourceAvailable: true);

        Assert.Equal([uploadDir, downloadDir, sourceDir], roots);

        // Deduplicates when UploadDirectory explicitly equals DownloadDirectory.
        var sameDirOptions = new MusicEnricherOptions
        {
            SourceDirectory = sourceDir,
            DownloadDirectory = downloadDir,
            UploadDirectory = downloadDir,
        };
        var deduped = ScannerBackgroundService.ResolveScanRoots(sameDirOptions, syncOptions, sourceAvailable: true);
        Assert.Equal([downloadDir, sourceDir], deduped);
    }

    [Fact]
    public async Task UploadAudioEndpoint_ReturnsConflictWhenNoUploadDirectoryConfigured()
    {
        var opts = new MusicEnricherOptions();
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        var httpContext = CreateMultipartContext("track.mp3", "abc"u8.ToArray());
        var result = await ImportEndpoints.UploadAudio(
            httpContext.Request,
            service,
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            CancellationToken.None);

        var (status, body) = await ExecuteResultAsync(result);
        Assert.Equal(StatusCodes.Status409Conflict, status);
        Assert.Contains("no_upload_directory", body, StringComparison.Ordinal);
        Assert.Contains("UploadDirectory", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UploadAudioEndpoint_RejectsUnsupportedExtensionWith422()
    {
        var opts = new MusicEnricherOptions { UploadDirectory = Path.Combine(_tempRoot, "uploads") };
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        var httpContext = CreateMultipartContext("cover.jpg", "not-audio"u8.ToArray());
        var result = await ImportEndpoints.UploadAudio(
            httpContext.Request,
            service,
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            CancellationToken.None);

        var (status, body) = await ExecuteResultAsync(result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status);
        Assert.Contains("unsupported_format", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UploadAudioEndpoint_RejectsOversizedFileWith413()
    {
        var opts = new MusicEnricherOptions
        {
            UploadDirectory = Path.Combine(_tempRoot, "uploads"),
            MaxBrowserUploadBytes = 10,
        };
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        var httpContext = CreateMultipartContext("big.flac", new byte[32]);
        var result = await ImportEndpoints.UploadAudio(
            httpContext.Request,
            service,
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            CancellationToken.None);

        var (status, body) = await ExecuteResultAsync(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status);
        Assert.Contains("file_too_large", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UploadAudioEndpoint_StagesValidFileAndReturns202()
    {
        var uploadDir = Path.Combine(_tempRoot, "uploads");
        var opts = new MusicEnricherOptions { UploadDirectory = uploadDir };
        var jobManager = new JobManager();
        var service = new BrowserUploadService(
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            jobManager,
            NullLogger<BrowserUploadService>.Instance);

        var bytes = "valid-mp3-data"u8.ToArray();
        var httpContext = CreateMultipartContext("02 - Reunion.mp3", bytes);
        var bodySizeFeature = new TestMaxRequestBodySizeFeature();
        httpContext.Features.Set<IHttpMaxRequestBodySizeFeature>(bodySizeFeature);

        var result = await ImportEndpoints.UploadAudio(
            httpContext.Request,
            service,
            new TestCurrentUserAccessor(TestCurrentUserAccessor.OwnerUser),
            new StaticOptionsMonitor<MusicEnricherOptions>(opts),
            CancellationToken.None);

        var (status, body) = await ExecuteResultAsync(result);
        Assert.Equal(StatusCodes.Status202Accepted, status);
        Assert.Contains("02 - Reunion.mp3", body, StringComparison.Ordinal);
        Assert.Contains("\"scanTriggered\":true", body, StringComparison.Ordinal);
        Assert.True(bodySizeFeature.MaxRequestBodySize >= opts.MaxBrowserUploadBytes);
        Assert.Single(Directory.GetFiles(uploadDir));
    }

    private static DefaultHttpContext CreateMultipartContext(string fileName, byte[] fileBytes)
    {
        const string boundary = "----MusicHoarderTestBoundary";
        using var multipart = new MultipartFormDataContent(boundary);
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(fileContent, "file", fileName);

        var bodyBytes = multipart.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.ContentType = $"multipart/form-data; boundary={boundary}";
        ctx.Request.Body = new MemoryStream(bodyBytes);
        ctx.Request.ContentLength = bodyBytes.Length;
        return ctx;
    }

    private static async Task<(int StatusCode, string Body)> ExecuteResultAsync(IResult result)
    {
        var ctx = new DefaultHttpContext();
        ctx.RequestServices = new EmptyServiceProvider();
        ctx.Response.Body = new MemoryStream();
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var reader = new StreamReader(ctx.Response.Body, Encoding.UTF8);
        return (ctx.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(Microsoft.Extensions.Logging.ILoggerFactory)
                ? NullLoggerFactory.Instance
                : null;
    }

    private sealed class TestMaxRequestBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("simulated disconnect");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
