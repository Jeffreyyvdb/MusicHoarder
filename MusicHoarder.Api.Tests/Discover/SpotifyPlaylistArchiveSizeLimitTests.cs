using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Discover;

/// <summary>
/// The Spotify Playlist Archive files come from third-party repos. A file that is oversized once
/// decompressed counts as an unreadable source.
/// </summary>
public class SpotifyPlaylistArchiveSizeLimitTests
{
    private const string Source = "https://example.test/archive";
    private const string PlaylistId = "AAAAAAAAAAAAAAAAAAAAAA";
    private const string MetadataUrl = $"{Source}/playlists/metadata/metadata-full.json.br";
    private const string TracksUrl = $"{Source}/playlists/pretty/{PlaylistId}.json";

    // Trailing whitespace is valid JSON, so only a size limit can refuse the padded files.
    private const int OversizedPaddingMiB = 96;

    private const string Metadata =
        "{\"" + PlaylistId + "\":{\"num_followers\":3,\"original_name\":\"Ordinary playlist\",\"snapshot_id\":\"snap\"}}";

    private const string Tracks =
        "{\"tracks\":[{\"artists\":[{\"name\":\"Ann\"}],\"duration_ms\":1000,\"name\":\"Ordinary track\","
        + "\"url\":\"https://open.spotify.com/track/BBBBBBBBBBBBBBBBBBBBBB\"}]}";

    [Fact]
    public async Task Browse_RefusesACatalogThatIsOversizedOnceDecompressed()
    {
        var compressed = Brotli(Metadata, OversizedPaddingMiB);
        Assert.True(compressed.Length < 64 * 1024, $"The fixture must stay small on the wire: {compressed.Length} bytes.");

        var playlists = await CreateClient(new() { [MetadataUrl] = compressed }).BrowseAsync(null, 10, default);

        Assert.Null(playlists);
    }

    [Fact]
    public async Task GetTracks_RefusesAnOversizedTracklist()
    {
        var client = CreateClient(new()
        {
            [MetadataUrl] = Brotli(Metadata, 0),
            [TracksUrl] = Padded(Tracks, OversizedPaddingMiB),
        });

        var tracks = await client.GetTracksAsync(PlaylistId, default);

        Assert.Null(tracks);
    }

    [Fact]
    public async Task OrdinaryFiles_AreStillRead()
    {
        var client = CreateClient(new()
        {
            [MetadataUrl] = Brotli(Metadata, 0),
            [TracksUrl] = Padded(Tracks, 0),
        });

        Assert.Equal("Ordinary playlist", Assert.Single((await client.BrowseAsync(null, 10, default))!).Name);
        Assert.Equal("Ordinary track", Assert.Single((await client.GetTracksAsync(PlaylistId, default))!.Tracks).Title);
    }

    private static byte[] Padded(string json, int paddingMiB)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(json) + paddingMiB * 1024 * 1024];
        bytes.AsSpan().Fill((byte)' ');
        Encoding.UTF8.GetBytes(json, bytes);
        return bytes;
    }

    private static byte[] Brotli(string json, int paddingMiB)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            brotli.Write(Padded(json, paddingMiB));
        return output.ToArray();
    }

    private static SpotifyPlaylistArchiveClient CreateClient(Dictionary<string, byte[]> files) =>
        new(new HttpClient(new Files(files)),
            new MemoryCache(new MemoryCacheOptions()),
            Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
            {
                SourceDirectory = "/s",
                DestinationDirectory = "/d",
                SpotifyPlaylistArchiveSources = [Source],
            }),
            NullLogger<SpotifyPlaylistArchiveClient>.Instance);

    private sealed class Files(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(files.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
