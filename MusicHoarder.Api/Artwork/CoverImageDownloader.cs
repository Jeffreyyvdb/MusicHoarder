using System.Net;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// Downloads cover image bytes from a provider CDN URL and validates them (minimum size + sniffed
/// image magic bytes). Shared by all URL-returning <see cref="ICoverArtProvider"/> implementations.
/// </summary>
public sealed class CoverImageDownloader(
    HttpClient httpClient,
    IOptions<MusicEnricherOptions> options,
    ILogger<CoverImageDownloader> logger)
{
    /// <summary>
    /// The image, or null when there is none worth having. Throws <see cref="HttpRequestException"/> when the
    /// image server is busy or broken, which says nothing about the cover.
    /// </summary>
    public async Task<FetchedCoverArt?> DownloadAsync(string url, string source, CancellationToken ct = default)
    {
        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            throw new HttpRequestException(
                $"The {source} image server answered {(int)response.StatusCode}.", null, response.StatusCode);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogDebug("Cover image download failed ({Status}) from {Source}", (int)response.StatusCode, source);
            return null;
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return Validate(bytes, response.Content.Headers.ContentType?.MediaType, source);
    }

    // Sniffed magic bytes win over the reported content-type (CDNs lie); the reported type is only
    // trusted when it at least claims to be an image. Tiny payloads are error pages or placeholders.
    public FetchedCoverArt? Validate(byte[] bytes, string? reportedContentType, string source)
    {
        if (bytes.Length < options.Value.ExternalCoverArtMinImageBytes)
        {
            logger.LogDebug("Rejected {Source} cover: {Bytes} bytes is below the minimum", source, bytes.Length);
            return null;
        }

        var contentType = CoverArtResolver.SniffImageMime(bytes)
            ?? (reportedContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
                ? reportedContentType
                : null);
        if (contentType is null)
        {
            logger.LogDebug("Rejected {Source} cover: response is not a recognizable image", source);
            return null;
        }

        return new FetchedCoverArt(bytes, contentType, source);
    }
}
