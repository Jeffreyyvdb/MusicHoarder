using MusicHoarder.Api.Discover;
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

    /// <summary>
    /// The same rule as <see cref="DownloadOwners"/>: outside hosted storage a download is built into
    /// the library owner's destination tree, so only the library owner's requests are ever fetched.
    /// </summary>
    public static bool CanBeStored(StorageMode storage, Guid requesterId) =>
        storage == StorageMode.Hosted || LibraryOwner.Owns(requesterId);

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
