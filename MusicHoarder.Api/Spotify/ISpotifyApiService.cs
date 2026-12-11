using System.Text.Json.Serialization;

namespace MusicHoarder.Api.Spotify;

public interface ISpotifyApiService
{
    Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default);
    Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default);
    Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default);

    /// <summary>
    /// Fetches a single playlist's metadata by id (<c>GET /playlists/{id}</c>), independent of whether it
    /// is in the user's own playlist list. A 404 (<see cref="SpotifyPlaylistLookupResult.Blocked"/>) means
    /// Spotify blocks the playlist — editorial/algorithmic playlists 404 for personal API apps — or it
    /// doesn't exist.
    /// </summary>
    Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default);

    /// <summary>
    /// The connected account's Liked Songs, bound to the access token held right now. The account id and
    /// every later call use that one token, so a sweep that began with one account cannot finish on another
    /// when Spotify is reconnected meanwhile. Bind once per sweep.
    /// </summary>
    Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default);
}

/// <summary>
/// Outcome of <see cref="ISpotifyApiService.GetPlaylistAsync"/>. <see cref="Found"/> carries the metadata;
/// <see cref="Blocked"/> distinguishes a 404 (editorial block / missing) from other failures.
/// </summary>
public record SpotifyPlaylistLookupResult(
    bool Found,
    SpotifyPlaylistItem? Playlist,
    bool Blocked,
    string? Message);

public record SpotifyLibraryMatchInfo(
    string MatchStatus,
    int? MatchedSongId,
    double? MatchConfidence,
    string? MatchedTitle,
    string? MatchedArtist,
    string? MatchedEnrichmentStatus);

public record SpotifyTrackItem(
    string SpotifyId,
    string Title,
    string Artist,
    string Album,
    string? AlbumArt,
    int DurationMs,
    DateTime AddedAt,
    string? Isrc = null,
    SpotifyLibraryMatchInfo? LibraryMatch = null,
    bool IsInWishlist = false);

public record SpotifyLikedSongsResponse(
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<SpotifyTrackItem> Items,
    [property: JsonIgnore] int? EntryCount = null)
{
    /// <summary>
    /// How many entries Spotify sent on this page, counting the ones <see cref="Items"/> leaves out
    /// (a track no longer available, a local file: no id). Paging advances by this; a page whose
    /// every entry was left out is not the end of the list.
    /// </summary>
    [JsonIgnore]
    public int Entries => EntryCount ?? Items.Count;
}

public record SpotifyPlaylistItem(
    string SpotifyId,
    string Name,
    string? Description,
    string? ImageUrl,
    int TrackCount,
    string? OwnerName);

public record SpotifyPlaylistsResponse(
    IReadOnlyList<SpotifyPlaylistItem> Items);

public record SpotifyPlaylistTracksResponse(
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<SpotifyTrackItem> Items,
    [property: JsonIgnore] int? EntryCount = null)
{
    /// <summary>
    /// How many entries Spotify sent on this page, counting the ones <see cref="Items"/> leaves out
    /// (a track no longer available, a local file: no id). Paging advances by this; a page whose
    /// every entry was left out is not the end of the list.
    /// </summary>
    [JsonIgnore]
    public int Entries => EntryCount ?? Items.Count;
}

/// <summary>
/// One Spotify account's Liked Songs, reached with the token that named the account. It never refreshes
/// or reloads that token: a 401 throws <see cref="SpotifyNotConnectedException"/>, and a rate limit that
/// is not waited out in place throws <see cref="SpotifyRateLimitException"/> with Spotify's Retry-After.
/// Each call takes at most <see cref="SpotifyApiService.MaxLibraryUris"/> tracks. These are the Library
/// endpoints that replaced <c>/me/tracks</c> in February 2026; the old ones answer a bare 403 to a
/// development-mode app.
/// </summary>
public interface ISpotifyLibraryWriter
{
    /// <summary>The Spotify user id (<c>GET /me</c>) the token belongs to.</summary>
    string AccountId { get; }

    /// <summary>Whether each track is in Liked Songs, in order.</summary>
    Task<IReadOnlyList<bool>> ContainsAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default);

    /// <summary>Saves tracks to Liked Songs (needs <c>user-library-modify</c>).</summary>
    Task SaveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default);

    /// <summary>Removes tracks from Liked Songs (needs <c>user-library-modify</c>).</summary>
    Task RemoveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default);
}
