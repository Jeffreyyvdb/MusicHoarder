namespace MusicHoarder.Api.Deezer;

public interface IDeezerCatalogService
{
    /// <summary>Exact lookup by ISRC (<c>GET /track/isrc:{isrc}</c>); null when not found.</summary>
    Task<DeezerCatalogTrack?> LookupByIsrcAsync(string isrc, CancellationToken ct = default);

    /// <summary>Fuzzy artist+title search (<c>GET /search</c>). Items are lightweight: no ISRC,
    /// release year or track position (those come from <see cref="LookupByIdAsync"/>).</summary>
    Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default);

    /// <summary>Like <see cref="SearchTracksAsync(string, CancellationToken)"/> with the caller's own
    /// result limit (1-50) instead of <c>DeezerApiSearchLimit</c>.</summary>
    Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, int limit, CancellationToken ct = default) =>
        SearchTracksAsync(query, ct);

    /// <summary>The track's current preview clip URL, read fresh from <c>GET /track/{id}</c> every call
    /// because the URL carries an expiring token (so neither this nor <see cref="LookupByIdAsync"/>'s
    /// cache may answer it). Null when Deezer has no such track or no clip.</summary>
    Task<string?> GetPreviewUrlAsync(string id, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>Hydrate a search hit to full detail (<c>GET /track/{id}</c>): ISRC, release year,
    /// track position.</summary>
    Task<DeezerCatalogTrack?> LookupByIdAsync(string id, CancellationToken ct = default);

    /// <summary>Finds an album id by artist + album name (<c>GET /search/album</c>).</summary>
    Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default);

    /// <summary>Album search hits with title + artist (<c>GET /search/album</c>) so callers can verify
    /// the match instead of trusting result order.</summary>
    Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default);

    /// <summary>Artist search hits with portrait URLs (<c>GET /search/artist</c>).</summary>
    /// <remarks>Throws <see cref="HttpRequestException"/> when the request failed, so callers can tell that from no hits.</remarks>
    Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistCandidatesAsync(string name, CancellationToken ct = default);

    /// <summary>Album search for a free-text query with the caller's own limit (1-50): hits carry
    /// cover, kind and track count. A failed request reads as no hits.</summary>
    Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumsAsync(string query, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeezerAlbumCandidate>>([]);

    /// <summary>Artist search for a free-text query with the caller's own limit (1-50).</summary>
    Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistsAsync(string query, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeezerArtistCandidate>>([]);

    /// <summary>An artist's most played tracks (<c>GET /artist/{id}/top</c>), most played first. Null
    /// when the request failed, which is not the same as an artist with no tracks.</summary>
    Task<IReadOnlyList<DeezerCatalogTrack>?> GetArtistTopTracksAsync(string artistId, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeezerCatalogTrack>?>(null);

    /// <summary>
    /// An album with its whole tracklist (<c>GET /album/{id}</c>, then every page of
    /// <c>/album/{id}/tracks</c>, which alone carries disc and position). Null when Deezer has no such
    /// album; throws <see cref="HttpRequestException"/> when the album or any page of its tracklist
    /// could not be read, so a caller never takes part of a tracklist for the whole.
    /// </summary>
    Task<DeezerAlbumDetail?> GetAlbumAsync(string albumId, CancellationToken ct = default);

    /// <summary>An album's largest cover, read without its tracklist; null when it cannot be read.</summary>
    async Task<string?> GetAlbumCoverUrlAsync(string albumId, CancellationToken ct = default) =>
        (await GetAlbumAsync(albumId, ct))?.CoverUrl;

    /// <summary>An artist by id (<c>GET /artist/{id}</c>); null when Deezer has no such artist, and
    /// throws <see cref="HttpRequestException"/> when it could not be read.</summary>
    Task<DeezerArtistCandidate?> GetArtistAsync(string artistId, CancellationToken ct = default) =>
        Task.FromResult<DeezerArtistCandidate?>(null);

    /// <summary>
    /// Every release the catalog lists for an artist (<c>GET /artist/{id}/albums</c>, paged to the end).
    /// Null when the listing could not be read — not the same as an artist with no releases, which the
    /// artist monitor must never mistake for one.
    /// </summary>
    Task<IReadOnlyList<DeezerArtistRelease>?> GetArtistReleasesAsync(string artistId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeezerArtistRelease>?>(null);

    // --- Playlists ---

    /// <summary>Full playlist metadata incl. checksum (<c>GET /playlist/{id}</c>); null if not found.</summary>
    Task<DeezerPlaylistSummary?> GetPlaylistAsync(string id, CancellationToken ct = default);

    /// <summary>Tracks of a playlist (<c>GET /playlist/{id}/tracks</c>), paged to completion unless
    /// <paramref name="maxTracks"/> caps the fetch. Lightweight (no ISRC); hydrate a track with
    /// <see cref="LookupByIdAsync"/> only when about to insert it. The result's
    /// <see cref="DeezerPlaylistTracksResult.IsComplete"/> is false when a page failed mid-run or the cap
    /// was hit — callers persisting a checksum must only advance it on a complete fetch.</summary>
    Task<DeezerPlaylistTracksResult> GetPlaylistTracksAsync(string id, int? maxTracks = null, CancellationToken ct = default);
}
