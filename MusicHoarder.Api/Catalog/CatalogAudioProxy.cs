using System.Buffers;
using System.Net;
using Microsoft.Extensions.Primitives;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Logging;

namespace MusicHoarder.Api.Catalog;

/// <summary>
/// Relays a googlevideo audio stream to the browser, range requests included, so the page's CSP
/// (<c>media-src 'self'</c>) holds and the signed URL never reaches the client.
/// </summary>
internal static class CatalogAudioProxy
{
    private static readonly TimeSpan NotYetValidRetry = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest wait for a fresh URL to start working, whatever moment YouTube named.</summary>
    private static readonly TimeSpan NotYetValidLimit = TimeSpan.FromSeconds(15);

    internal static async Task<IResult> StreamAsync(
        string deezerId,
        HttpContext context,
        ICatalogAudioResolver resolver,
        CatalogHttpClient http,
        ILogger logger,
        bool showHostDetails,
        CancellationToken ct)
    {
        var range = context.Request.Headers.Range;
        var client = http.Client;

        HttpResponseMessage? upstream = null;
        try
        {
            // The signed URL can die before its expire= says so (an IP change, a revoked token): once, drop it and ask again.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var audio = await resolver.ResolveAsync(deezerId, ct);
                if (!CatalogHosts.IsGoogleVideo(audio.StreamUrl))
                    return Results.Json(new { error = "youtube_failed", message = "The resolved audio URL is not a YouTube one." }, statusCode: StatusCodes.Status422UnprocessableEntity);

                var sentAt = DateTimeOffset.UtcNow;
                var giveUp = sentAt + NotYetValidLimit;
                upstream = await SendAsync(client, audio.StreamUrl, range, ct);

                // A URL YouTube has just handed out answers 403 for its first seconds. Another one would be
                // as fresh, so wait for this one: it usually works a little before the moment named. What counts
                // is when it was asked: the answer to an early question can come after that moment.
                while (upstream.StatusCode == HttpStatusCode.Forbidden && sentAt < audio.AvailableAt && sentAt < giveUp)
                {
                    upstream.Dispose();
                    upstream = null;
                    await Task.Delay(NotYetValidRetry, ct);
                    sentAt = DateTimeOffset.UtcNow;
                    upstream = await SendAsync(client, audio.StreamUrl, range, ct);
                }

                if (attempt == 0 && IsStaleUrlStatus(upstream.StatusCode))
                {
                    logger.LogInformation("googlevideo answered {Status} for catalog track {DeezerId}; resolving again", (int)upstream.StatusCode, LogSanitizer.ForLog(deezerId));
                    upstream.Dispose();
                    upstream = null;
                    resolver.Invalidate(deezerId, audio.StreamUrl);
                    continue;
                }

                break;
            }

            if (upstream is null || !CatalogHttp.PassThroughStatuses.Contains(upstream.StatusCode))
            {
                logger.LogWarning("googlevideo answered {Status} for catalog track {DeezerId}", upstream is null ? 0 : (int)upstream.StatusCode, LogSanitizer.ForLog(deezerId));
                return Results.Json(new { error = "upstream_failed", message = "YouTube would not serve the audio." }, statusCode: StatusCodes.Status502BadGateway);
            }

            CopyHeaders(upstream, context.Response);
            await using var audioStream = await upstream.Content.ReadAsStreamAsync(ct);
            await CopyAsync(audioStream, context.Response.Body, CatalogHttp.SilenceTimeout, ct);
            return Results.Empty;
        }
        catch (CatalogResolveException ex)
        {
            return CatalogEndpoints.ResolveFailure(ex, showHostDetails);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The listener skipped or left; nothing to answer.
            return Results.Empty;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not reach googlevideo for catalog track {DeezerId}", LogSanitizer.ForLog(deezerId));
            if (context.Response.HasStarted)
                return Results.Empty;
            // The audio's length and range may already be set; the error body must not carry them.
            context.Response.Clear();
            return Results.Json(new { error = "upstream_failed", message = "YouTube would not serve the audio." }, statusCode: StatusCodes.Status502BadGateway);
        }
        finally
        {
            upstream?.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, StringValues range, CancellationToken ct)
    {
        using var headersBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headersBudget.CancelAfter(CatalogHttp.HeadersTimeout);
        return await client.SendAsync(BuildUpstreamRequest(url, range), HttpCompletionOption.ResponseHeadersRead, headersBudget.Token);
    }

    /// <summary>
    /// Copies until the end, and gives up on a source that sends nothing for <paramref name="silence"/>.
    /// Only reading is timed: a paused player may leave its side unread for as long as it likes.
    /// </summary>
    internal static async Task CopyAsync(Stream source, Stream destination, TimeSpan silence, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
                patience.CancelAfter(silence);
                var read = await source.ReadAsync(buffer, patience.Token);
                if (read == 0)
                    return;
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static bool IsStaleUrlStatus(HttpStatusCode status) =>
        status is HttpStatusCode.Forbidden or HttpStatusCode.Gone;

    internal static HttpRequestMessage BuildUpstreamRequest(string url, StringValues range)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!StringValues.IsNullOrEmpty(range))
            request.Headers.TryAddWithoutValidation("Range", range.ToString());
        return request;
    }

    /// <summary>Status and the headers a player needs to seek, copied as the CDN sent them.</summary>
    internal static void CopyHeaders(HttpResponseMessage upstream, HttpResponse downstream)
    {
        downstream.StatusCode = (int)upstream.StatusCode;
        var content = upstream.Content.Headers;
        downstream.ContentType = content.ContentType?.ToString() ?? "audio/mp4";
        if (content.ContentLength is { } length)
            downstream.ContentLength = length;
        if (content.ContentRange is { } contentRange)
            downstream.Headers.ContentRange = contentRange.ToString();
        downstream.Headers.AcceptRanges = upstream.Headers.AcceptRanges.Count > 0
            ? string.Join(", ", upstream.Headers.AcceptRanges)
            : "bytes";
        downstream.Headers.CacheControl = "private, no-store";
    }
}
