using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using MusicHoarder.Api.Catalog;
using MusicHoarder.Api.Deezer;

namespace MusicHoarder.Api.Tests.Catalog;

/// <summary>Every track's video is <c>vid123</c> unless <c>find</c> says otherwise; <c>open</c> answers for the stream.</summary>
internal sealed class FakeLocator(
    Func<CatalogVideo, ResolvedAudio> open, Func<DeezerCatalogTrack, IReadOnlySet<string>, CatalogVideo>? find = null) : ICatalogAudioLocator
{
    private int searches;
    private int calls;
    public int Searches => searches;
    public int Calls => calls;
    public TaskCompletionSource? Gate { get; init; }

    public Task<CatalogVideo> FindVideoAsync(DeezerCatalogTrack track, IReadOnlySet<string> rejected, CancellationToken ct)
    {
        Interlocked.Increment(ref searches);
        return Task.FromResult(find?.Invoke(track, rejected) ?? new CatalogVideo("vid123", "Artist - Title", 223_000));
    }

    public async Task<ResolvedAudio> OpenAsync(CatalogVideo video, CancellationToken ct)
    {
        Interlocked.Increment(ref calls);
        if (Gate is not null)
            await Gate.Task;
        return open(video);
    }
}

internal sealed class FakeVideoStore : ICatalogVideoStore
{
    public ConcurrentDictionary<string, CatalogVideo> Videos { get; } = new();

    public Task<CatalogVideo?> FindAsync(string deezerId, CancellationToken ct) => Task.FromResult(Videos.GetValueOrDefault(deezerId));

    public Task SaveAsync(string deezerId, CatalogVideo video, CancellationToken ct)
    {
        Videos[deezerId] = video;
        return Task.CompletedTask;
    }
}

internal sealed class FakeResolver(Func<int, ResolvedAudio> resolve) : ICatalogAudioResolver
{
    public int Resolves { get; private set; }
    public int Invalidations { get; private set; }

    public Task<ResolvedAudio> ResolveAsync(string deezerId, CancellationToken ct) => Task.FromResult(resolve(Resolves++));

    public bool Warm(string deezerId) => true;

    public void Invalidate(string deezerId, string staleUrl) => Invalidations++;
}

internal static class CatalogTestData
{
    public static ResolvedAudio Audio(string host = "rr1.googlevideo.com", long? expire = null) => new(
        $"https://{host}/videoplayback?id=1&expire={expire ?? DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeSeconds()}",
        "audio/mp4", "vid123", "Artist - Title (Official Video)", 223_000);

    public static HttpContext ContextWithBody(string? range = null)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        if (range is not null)
            context.Request.Headers.Range = range;
        return context;
    }

    public static byte[] BodyOf(HttpContext context)
    {
        var stream = (MemoryStream)context.Response.Body;
        return stream.ToArray();
    }

    public static HttpResponseMessage Response(HttpStatusCode status, byte[]? body = null, string contentType = "audio/mp4")
    {
        var response = new HttpResponseMessage(status);
        if (body is not null)
        {
            response.Content = new ByteArrayContent(body);
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        }
        return response;
    }
}
