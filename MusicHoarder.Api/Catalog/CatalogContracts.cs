using System.Net;
using System.Text.RegularExpressions;
using MusicHoarder.Api.Deezer;

namespace MusicHoarder.Api.Catalog;

/// <summary>
/// One catalog track. <see cref="Disc"/> and <see cref="Position"/> are set on an album's tracklist only.
/// <see cref="LikeWaiting"/> is a like the song gets when it arrives; <see cref="SongId"/> is the library song
/// its request delivered.
/// </summary>
public sealed record CatalogTrack(
    string DeezerId,
    string Title,
    string Artist,
    string? Album,
    int DurationMs,
    string? CoverUrl,
    bool Explicit,
    string? WishlistStatus,
    string? AlbumId = null,
    string? ArtistId = null,
    int? Disc = null,
    int? Position = null,
    int? WishlistItemId = null,
    bool LikeWaiting = false,
    int? SongId = null)
{
    internal static CatalogTrack From(DeezerCatalogTrack track, CatalogRequest? request) => new(
        track.Id,
        track.Title,
        track.Artist,
        string.IsNullOrWhiteSpace(track.AlbumName) ? null : track.AlbumName,
        track.DurationMs,
        track.CoverUrl,
        track.Explicit,
        request?.Status,
        track.AlbumId,
        track.ArtistId,
        WishlistItemId: request?.ItemId,
        LikeWaiting: request?.LikeWaiting ?? false,
        SongId: request?.SongId);

    /// <summary>A track of <paramref name="album"/>: it takes the album's title, id and cover.</summary>
    internal static CatalogTrack From(DeezerAlbumTrackItem track, DeezerAlbumDetail album, CatalogRequest? request) => new(
        track.Id!,
        track.Title ?? "",
        track.Artist ?? album.Artist ?? "",
        album.Title,
        track.DurationMs,
        album.CoverUrl,
        track.Explicit,
        request?.Status,
        album.Id,
        track.ArtistId ?? album.ArtistId,
        track.DiscNumber,
        track.TrackNumber,
        request?.ItemId,
        request?.LikeWaiting ?? false,
        request?.SongId);
}

/// <summary>The caller's wishlist row for a catalog track.</summary>
internal sealed record CatalogRequest(int ItemId, string Status, bool LikeWaiting, int? SongId);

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

/// <summary>The YouTube video a catalog track plays from.</summary>
public sealed record CatalogVideo(string Id, string Title, int? DurationMs);

/// <summary>A YouTube audio stream found for a catalog track. The URL is a signed, expiring googlevideo link.</summary>
/// <param name="AvailableAt">Until then YouTube may answer 403 for the URL, a few seconds after handing it out; null when it named no moment.</param>
public sealed record ResolvedAudio(
    string StreamUrl,
    string ContentType,
    string YouTubeVideoId,
    string VideoTitle,
    int? DurationMs,
    DateTimeOffset? AvailableAt = null);

public enum CatalogResolveFailure
{
    /// <summary>Deezer has no such track, or YouTube has nothing usable for it.</summary>
    NotFound,
    /// <summary>yt-dlp ran and failed.</summary>
    YtDlpFailed,
    /// <summary>Deezer could not be reached or refused the lookup.</summary>
    CatalogUnavailable,
    /// <summary>The chosen video cannot be watched any more, or not from here. Another one may do.</summary>
    VideoGone,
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
/// The client for googlevideo and YouTube Music. It is built by hand rather than taken from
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

    /// <summary>The longest a stream under way may send nothing.</summary>
    internal static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(30);

    internal static HttpStatusCode[] PassThroughStatuses { get; } =
        [HttpStatusCode.OK, HttpStatusCode.PartialContent, HttpStatusCode.RequestedRangeNotSatisfiable];

    /// <summary>Reads <paramref name="source"/> to its end, or null once it passes <paramref name="cap"/> bytes.</summary>
    internal static async Task<byte[]?> ReadCappedAsync(Stream source, int cap, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > cap)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
