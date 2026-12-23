using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Tests.Deezer;

namespace MusicHoarder.Api.Tests.Catalog;

public class CatalogPreviewCacheBudgetTests
{
    private const long MaxRetainedBytes = 64L * 1024 * 1024;
    private const int Clips = 40;

    [Fact]
    public async Task PreviewsOfManyDistinctTracks_DoNotAccumulatePastATotalBudget()
    {
        var clip = new byte[CatalogPreviewService.MaxClipBytes];
        var deezer = new FakeDeezerCatalogService();
        for (var id = 1; id <= Clips; id++)
            deezer.PreviewUrls[id.ToString()] = $"https://cdnt-preview.dzcdn.net/stream/{id}.mp3";

        var cdnUp = true;
        var handler = new FakeHandler(_ => cdnUp
            ? CatalogTestData.Response(HttpStatusCode.OK, clip, "audio/mpeg")
            : CatalogTestData.Response(HttpStatusCode.ServiceUnavailable));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new CatalogPreviewService(
            deezer, FakeHandler.Client(handler), cache, NullLogger<CatalogPreviewService>.Instance);

        // Every preview is served, whether or not it is kept.
        for (var id = 1; id <= Clips; id++)
            Assert.IsType<FileContentHttpResult>(await Preview(service, id));

        // With the CDN gone, only a clip still held in memory can be answered.
        cdnUp = false;
        long retained = 0;
        for (var id = 1; id <= Clips; id++)
        {
            if (await Preview(service, id) is FileContentHttpResult held)
                retained += held.FileContents.Length;
        }

        Assert.True(retained > 0, "Previews are no longer cached at all.");
        Assert.True(retained <= MaxRetainedBytes,
            $"{Clips} requests left {retained} bytes of clips in memory (budget {MaxRetainedBytes}).");
    }

    private static Task<IResult> Preview(CatalogPreviewService service, int id) =>
        CatalogEndpoints.Preview(id.ToString(), new DefaultHttpContext(), service,
            NullLogger<CatalogPreviewService>.Instance, CancellationToken.None);
}
