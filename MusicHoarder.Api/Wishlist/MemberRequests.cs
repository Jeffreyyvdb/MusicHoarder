using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Discover;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Import;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Wishlist;

/// <summary>
/// What differs when the account asking for music is not the library owner: whether the instance can
/// store its downloads at all, which sources it may subscribe to, and what it is told when a download
/// fails. The request routes ask here, so the library owner's path stays as it was and nobody else's
/// reaches the library owner's Spotify account. How the download worker hears of a request is
/// <see cref="Endpoints.DownloadKick"/>.
/// </summary>
public static class MemberRequests
{
    public const string NeedsHostedStorage = "requests_need_hosted_storage";
    public const string SpotifySourceUnavailable = "spotify_source_unavailable";
    public const string InvalidSpotifyTrackId = "invalid_spotify_id";
    public const string YouTubeListUnavailable = "youtube_list_unavailable";

    // The lists YouTube keeps for the signed-in account: Liked videos, Watch later, YouTube Music likes.
    private static readonly string[] PersonalYouTubeLists = ["LL", "WL", "LM"];

    public const string DownloadFailed = "The download did not succeed.";
    public const string NothingFound = "No download was found for this track.";
    public const string ProviderUnavailable = "A download provider is temporarily unreachable.";
    public const string RateLimited = "Downloads are temporarily rate-limited. Try again later.";
    public const string GeoBlocked = "This track is blocked in the server's region.";
    public const string AgeRestricted = "This track is age-restricted and could not be downloaded.";
    public const string PrivateSource = "This track's source is private, limited to certain viewers or no longer available.";
    public const string YouTubeBlocked = "YouTube is temporarily blocking this server. Try again later.";
    public const string TimedOut = "The download timed out. Try again later.";

    /// <summary>
    /// Maps raw provider errors to a safe, categorized failure message for non-admin callers
    /// without leaking host paths, cookies, hostnames, provider names, or raw worker stderr.
    /// </summary>
    public static string CategorizeError(
        string? lastError,
        string status,
        IReadOnlyList<WishlistProviderAttempt>? attempts = null)
    {
        if (string.Equals(status, nameof(WishlistItemStatus.NotFound), StringComparison.OrdinalIgnoreCase))
            return NothingFound;

        if (lastError == Library.SongReportService.WishlistReportedError)
            return lastError;

        if (!string.IsNullOrWhiteSpace(lastError))
        {
            var raw = lastError;

            // First: a download that fell back to YouTube also carries the outage of the source before it.
            // A video refused here reads like one YouTube refused, or it would tell what the instance's account can open.
            if (raw.Contains(YtDlpErrors.NotOpenToEverybody, StringComparison.Ordinal)
                || raw.Contains("members-only", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("join this channel", StringComparison.OrdinalIgnoreCase))
                return PrivateSource;

            if (YtDlpErrors.LooksLikeBotCheck(raw) || YtDlpErrors.LooksLikeNoUsableFormats(raw))
                return YouTubeBlocked;

            if (raw.Contains("429", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("rate-limit", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("quota", StringComparison.OrdinalIgnoreCase))
                return RateLimited;

            if (raw.Contains("available in your country", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("geo-block", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("geo-restrict", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("blocked in your", StringComparison.OrdinalIgnoreCase))
                return GeoBlocked;

            if (raw.Contains("age-restrict", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("age restrict", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("confirm your age", StringComparison.OrdinalIgnoreCase))
                return AgeRestricted;

            if (raw.Contains("private video", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("video is private", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("video unavailable", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("has been removed", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("copyright", StringComparison.OrdinalIgnoreCase))
                return PrivateSource;

            if (raw.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("reset by peer", StringComparison.OrdinalIgnoreCase))
                return TimedOut;

            if (raw.Contains(" unavailable", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("name or service not known", StringComparison.OrdinalIgnoreCase))
                return ProviderUnavailable;

            if (raw.Contains("no results", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("no acceptable", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("only clean edit", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("no lossless source", StringComparison.OrdinalIgnoreCase))
                return NothingFound;
        }

        if (attempts is { Count: > 0 } && attempts.All(a => string.Equals(a.Status, "Unavailable", StringComparison.OrdinalIgnoreCase)))
            return ProviderUnavailable;

        return DownloadFailed;
    }

    /// <summary>Why a pasted YouTube video could not be read, for a caller who may not see the host.</summary>
    public static string UnreadableVideo(YouTubeProbeOutcome probe) => ReasonFor(probe.Hint, probe.Detail) switch
    {
        YouTubeBlocked or RateLimited => YouTubeBlocked,
        PrivateSource => "That video is private, limited to certain viewers or no longer available.",
        AgeRestricted => "That video is age-restricted and cannot be added.",
        GeoBlocked => "That video is blocked in the server's region.",
        TimedOut => "YouTube took too long to answer. Try again in a moment.",
        _ => "Could not read that YouTube video. It may be private, age-restricted or unavailable.",
    };

    /// <summary>Why a pasted YouTube playlist could not be read, for a caller who may not see the host.</summary>
    public static string UnreadablePlaylist(YouTubePlaylistOutcome read) => ReasonFor(read.Hint, read.Detail) switch
    {
        YouTubeBlocked or RateLimited => YouTubeBlocked,
        TimedOut => "YouTube took too long to answer. Try again in a moment.",
        _ => "Could not read that YouTube playlist. It may be private or no longer exist.",
    };

    private static string ReasonFor(string? hint, string? detail) =>
        CategorizeError(detail ?? hint, nameof(WishlistItemStatus.Failed));

    /// <summary>
    /// The same rule as <see cref="DownloadOwners"/>: outside hosted storage a download is built into
    /// the library owner's destination tree, so only the library owner's requests are ever fetched.
    /// </summary>
    public static bool CanBeStored(StorageMode storage, Guid requesterId) =>
        storage == StorageMode.Hosted || LibraryOwner.Owns(requesterId);

    /// <summary>
    /// The capabilities a client is told an account has. One whose requests would all be refused is not
    /// offered them; the grant itself stays, for when the instance moves to hosted storage.
    /// </summary>
    public static Capability Offered(Capability effective, StorageMode storage, Guid userId) =>
        CanBeStored(storage, userId) ? effective : effective & ~Capability.DownloadMusic;

    public static IResult StorageRefusal() => Refusal(
        NeedsHostedStorage,
        "Requests are not available",
        "This server keeps one shared music folder, so it cannot download music into your own library. Ask its administrator to add what you are looking for.");

    /// <summary>Liked Songs and a live Spotify playlist are read through the library owner's Spotify account.</summary>
    public static bool ReadsTheLibraryOwnersSpotify(WishlistSourceType type) =>
        type is WishlistSourceType.LikedSongs or WishlistSourceType.Playlist;

    public static IResult SpotifySourceRefusal() => Refusal(
        SpotifySourceUnavailable,
        "Spotify playlists are not available",
        "Only the library owner can subscribe to their Spotify likes or playlists. A playlist from Discover, Deezer or YouTube works.");

    /// <summary>
    /// Whether a YouTube list may be read for anyone but the library owner: a well-formed id, and not one
    /// of the lists YouTube keeps per account, which would name whoever the instance's cookies belong to.
    /// </summary>
    public static bool MayReadYouTubeList(string? playlistId) =>
        PlaylistUrlParser.IsYouTubeListId(playlistId)
        && !PersonalYouTubeLists.Contains(playlistId, StringComparer.OrdinalIgnoreCase);

    public static IResult YouTubeListRefusal() => Refusal(
        YouTubeListUnavailable,
        "That YouTube list cannot be added",
        "Liked videos, Watch later and other lists tied to a YouTube account are not available. "
            + "A link to a public playlist works.",
        StatusCodes.Status400BadRequest);

    /// <summary>A Spotify track id is later put into a URL, so anyone but the library owner must send a real one.</summary>
    public static IResult SpotifyTrackIdRefusal() => Refusal(
        InvalidSpotifyTrackId,
        "Not a Spotify track",
        "A Spotify track id is 22 letters and digits, as in open.spotify.com/track/….",
        StatusCodes.Status400BadRequest);

    private static IResult Refusal(string code, string title, string detail, int status = StatusCodes.Status409Conflict) =>
        Results.Problem(
            title: title,
            detail: detail,
            statusCode: status,
            extensions: new Dictionary<string, object?> { ["errorCode"] = code });
}
