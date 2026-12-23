using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.StreamingFlac;
using MusicHoarder.Api.Tests.Download;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>
/// The acquisition sidecar shares only the downloads folder with the API, so a download is accepted only
/// when the file this request asked for is there.
/// </summary>
public sealed class StreamingFlacRequestedFileTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("mh-sidecar-path-").FullName;
    private string Staging => Path.Combine(root, "downloads");
    private string Library => Path.Combine(root, "library");

    public StreamingFlacRequestedFileTests()
    {
        Directory.CreateDirectory(Staging);
        Directory.CreateDirectory(Library);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData(StorageMode.Folders)]
    [InlineData(StorageMode.Hosted)]
    public async Task AReplyNamingALibraryFile_LeavesThatFileUntouched(StorageMode storage)
    {
        var libraryFile = CopyFixture(Path.Combine(Library, "song.flac"));
        var before = await File.ReadAllBytesAsync(libraryFile);

        var item = await DownloadAsync(storage, _ => libraryFile);

        Assert.True(File.Exists(libraryFile), "the library file was moved away");
        Assert.Equal(before, await File.ReadAllBytesAsync(libraryFile));
        Assert.NotEqual(WishlistItemStatus.Downloaded, item.Status);
    }

    [Fact]
    public async Task ALinkInStagingToALibraryFile_LeavesThatFileUntouched()
    {
        var libraryFile = CopyFixture(Path.Combine(Library, "song.flac"));
        var before = await File.ReadAllBytesAsync(libraryFile);

        var item = await DownloadAsync(StorageMode.Folders, requested =>
        {
            File.CreateSymbolicLink(requested, libraryFile);
            return requested;
        });

        Assert.Equal(before, await File.ReadAllBytesAsync(libraryFile));
        Assert.NotEqual(WishlistItemStatus.Downloaded, item.Status);
    }

    [Fact]
    public async Task ALinkedFolderInsideStaging_LeavesTheLibraryUntouched()
    {
        var outside = Path.Combine(Library, "album");
        Directory.CreateDirectory(outside);
        var libraryFile = "";
        byte[] before = [];

        var item = await DownloadAsync(StorageMode.Folders, requested =>
        {
            var folder = Path.GetDirectoryName(requested)!;
            libraryFile = CopyFixture(Path.Combine(outside, Path.GetFileName(requested)));
            before = File.ReadAllBytes(libraryFile);
            Directory.Delete(folder, recursive: true);
            Directory.CreateSymbolicLink(folder, outside);
            return requested;
        });

        Assert.True(File.Exists(libraryFile), "the library file was moved away");
        Assert.Equal(before, await File.ReadAllBytesAsync(libraryFile));
        Assert.NotEqual(WishlistItemStatus.Downloaded, item.Status);
    }

    [Fact]
    public async Task TheRequestedFile_IsDownloaded()
    {
        var item = await DownloadAsync(StorageMode.Folders, CopyFixture);

        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
    }

    [Fact]
    public async Task ADownloadsFolderThatIsALink_StillWorks()
    {
        var target = Path.Combine(root, "other-disk");
        Directory.CreateDirectory(target);
        Directory.Delete(Staging);
        Directory.CreateSymbolicLink(Staging, target);

        // The sidecar resolves links, so it names the file by its real path.
        var item = await DownloadAsync(StorageMode.Folders, requested =>
        {
            CopyFixture(requested);
            return Path.Combine(target, Path.GetRelativePath(Staging, requested));
        });

        Assert.Equal(WishlistItemStatus.Downloaded, item.Status);
    }

    private static string CopyFixture(string destination)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.flac"), destination);
        return destination;
    }

    private async Task<WishlistItem> DownloadAsync(StorageMode storage, Func<string, string> reply)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
        {
            SourceDirectory = Path.Combine(root, "source"),
            DestinationDirectory = Library, // writable for the API, never mounted in the sidecar
            DownloadDirectory = Staging,
            ContentStoreDirectory = Path.Combine(Staging, "content"),
            StorageMode = storage,
            DownloadProviders = ["spotiflac"],
        });
        var sidecarOptions = new MutableOptionsMonitor<StreamingFlacOptions>(
            new StreamingFlacOptions { SidecarUrl = "http://sidecar.test:8000" });
        var provider = new StreamingFlacDownloadProvider(
            new StreamingFlacSidecarClient(
                new HttpClient(new Sidecar(reply)), sidecarOptions, NullLogger<StreamingFlacSidecarClient>.Instance),
            catalogSearch: null!, // never asked without Spotify credentials
            new NoCredentials(),
            sidecarOptions,
            options,
            NullLogger<StreamingFlacDownloadProvider>.Instance);
        var processor = new WishlistDownloadProcessor(
            [provider],
            new DownloadProgressTracker(),
            new FakeMusicVideoDownloader(),
            new MusicVideoChannel(),
            new FakeDownloadArtworkEmbedder(),
            new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
            TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance);

        await using var db = new MusicHoarderDbContext(
            new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var item = new WishlistItem
        {
            OwnerUserId = WellKnownUsers.OwnerId,
            SpotifyTrackId = "4u7EnebtmKWzUH433cf5Qv",
            Artist = "Requested Artist",
            Title = "Requested Title",
            Album = "Requested Album",
            DurationMs = 200_000,
            Status = WishlistItemStatus.Pending,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        db.WishlistItems.Add(item);
        await db.SaveChangesAsync();
        await processor.ProcessBatchAsync(db, WellKnownUsers.OwnerId, default);
        return item;
    }

    private sealed class Sidecar(Func<string, string> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
            var requested = Path.Combine(
                body.GetProperty("output_dir").GetString()!, body.GetProperty("filename_stem").GetString()! + ".flac");
            var json = JsonSerializer.Serialize(new { status = "ok", file = reply(requested), provider = "tidal" });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class NoCredentials : ISpotifyAppCredentialsProvider
    {
        public Task<(string? ClientId, string? ClientSecret)> ResolveAsync(CancellationToken ct = default) =>
            Task.FromResult<(string?, string?)>((null, null));
    }
}
