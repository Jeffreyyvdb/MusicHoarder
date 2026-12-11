using System.Net;
using System.Text.RegularExpressions;
using MusicHoarder.Api.Deezer;

namespace MusicHoarder.Api.Catalog;

/// <summary>
/// One catalog track. Carries only whether a clip exists: the clip URL holds an expiring token and is
/// served through <c>/api/catalog/preview/{deezerId}</c> instead. <see cref="Disc"/> and
/// <see cref="Position"/> are set on an album's tracklist only.
/// </summary>
public sealed record CatalogTrack(
    string DeezerId,
    string Title,
    string Artist,
    string? Album,
    int DurationMs,
    string? CoverUrl,
    bool Explicit,
    bool HasPreview,
    string? WishlistStatus,
    string? AlbumId = null,
    string? ArtistId = null,
    int? Disc = null,
    int? Position = null)
{
    internal static CatalogTrack From(DeezerCatalogTrack track, string? wishlistStatus) => new(
        track.Id,
        track.Title,
        track.Artist,
        string.IsNullOrWhiteSpace(track.AlbumName) ? null : track.AlbumName,
        track.DurationMs,
        track.CoverUrl,
        track.Explicit,
        !string.IsNullOrEmpty(track.PreviewUrl),
        wishlistStatus,
        track.AlbumId,
        track.ArtistId);

    /// <summary>A track of <paramref name="album"/>: it takes the album's title, id and cover.</summary>
    internal static CatalogTrack From(DeezerAlbumTrackItem track, DeezerAlbumDetail album, string? wishlistStatus) => new(
        track.Id!,
        track.Title ?? "",
        track.Artist ?? album.Artist ?? "",
        album.Title,
        track.DurationMs,
        album.CoverUrl,
        track.Explicit,
        track.HasPreview,
        wishlistStatus,
        album.Id,
        track.ArtistId ?? album.ArtistId,
        track.DiscNumber,
        track.TrackNumber);
}

public sealed record CatalogArtistHit(string DeezerId, string Name, string? PictureUrl, int Fans, int AlbumCount);

/// <summary><see cref="Kind"/> is <c>album</c>, <c>single</c>, <c>ep</c> or <c>compilation</c>.</summary>
public sealed record CatalogAlbumHit(
    string DeezerId,
    string Title,
    string Artist,
    string? ArtistId,
    string? CoverUrl,
    string Kind,
    int TrackCount,
    bool Explicit);

public sealed record CatalogSearchResponse(
    IReadOnlyList<CatalogArtistHit> Artists,
    IReadOnlyList<CatalogAlbumHit> Albums,
    IReadOnlyList<CatalogTrack> Tracks);

/// <summary>An album with its whole tracklist in disc and position order.</summary>
public sealed record CatalogAlbum(
    string DeezerId,
    string Title,
    string Artist,
    string? ArtistId,
    string? ReleaseDate,
    string? CoverUrl,
    string Kind,
    bool Explicit,
    IReadOnlyList<CatalogTrack> Tracks);

/// <summary>One release on an artist page; <see cref="DeezerId"/> is the edition worth opening.</summary>
public sealed record CatalogRelease(
    string DeezerId,
    string Kind,
    string Title,
    string? ReleaseDate,
    string? CoverUrl,
    bool Explicit,
    bool Upcoming);

/// <summary>An artist page: top tracks and the folded discography. <see cref="ReleasesUnavailable"/> is
/// true when the listing could not be read, which an empty <see cref="Releases"/> must not be mistaken for.</summary>
public sealed record CatalogArtist(
    string DeezerId,
    string Name,
    string? PictureUrl,
    int Fans,
    int AlbumCount,
    IReadOnlyList<CatalogTrack> TopTracks,
    IReadOnlyList<CatalogRelease> Releases,
    bool ReleasesUnavailable);

public sealed record FullTrackResolveResponse(string YouTubeVideoId, string VideoTitle, int? DurationMs);

/// <summary>A YouTube audio stream found for a catalog track. The URL is a signed, expiring googlevideo link.</summary>
public sealed record ResolvedAudio(
    string StreamUrl,
    string ContentType,
    string YouTubeVideoId,
    string VideoTitle,
    int? DurationMs);

public enum CatalogResolveFailure
{
    /// <summary>Deezer has no such track, or YouTube has nothing usable for it.</summary>
    NotFound,
    /// <summary>yt-dlp ran and failed.</summary>
    YtDlpFailed,
    /// <summary>Deezer could not be reached or refused the lookup.</summary>
    CatalogUnavailable,
    /// <summary>The yt-dlp binary is not there.</summary>
    YtDlpMissing,
}

public sealed class CatalogResolveException(CatalogResolveFailure kind, string message) : Exception(message)
{
    public CatalogResolveFailure Kind { get; } = kind;
}

internal static partial class CatalogIds
{
    // Deezer ids are 64-bit numbers; the cap keeps a route value from becoming a cache key of any size.
    [GeneratedRegex(@"^[0-9]{1,19}$")]
    private static partial Regex DigitsOnly();

    internal static bool IsValid(string? id) => id is not null && DigitsOnly().IsMatch(id);
}

internal static class CatalogHosts
{
    internal static bool IsDeezerCdn(string? url) => IsHttpsHostOrSubdomain(url, "dzcdn.net");

    internal static bool IsGoogleVideo(string? url) => IsHttpsHostOrSubdomain(url, "googlevideo.com");

    internal static bool IsHostOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>The host of an https URL on the default port with no user info; null for anything else.</summary>
    internal static string? HttpsHostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.IdnHost
            : null;

    private static bool IsHttpsHostOrSubdomain(string? url, string domain) =>
        HttpsHostOf(url) is { } host && IsHostOrSubdomain(host, domain);
}

/// <summary>
/// The client for Deezer's clip CDN and googlevideo. It is built by hand rather than taken from
/// <c>IHttpClientFactory</c>, because ServiceDefaults gives every factory client a standard resilience
/// handler (a 30 s total timeout and retries) that would cut a song mid-stream and replay a request
/// after its body started. This one has no total timeout and redirects are off (a redirect could leave
/// the host allow-list); callers bound the wait for response headers with <see cref="HeadersTimeout"/>.
/// </summary>
public sealed class CatalogHttpClient(HttpClient client)
{
    public HttpClient Client { get; } = client;
}

internal static class CatalogHttp
{
    internal static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(20);

    internal static HttpStatusCode[] PassThroughStatuses { get; } =
        [HttpStatusCode.OK, HttpStatusCode.PartialContent, HttpStatusCode.RequestedRangeNotSatisfiable];
}
