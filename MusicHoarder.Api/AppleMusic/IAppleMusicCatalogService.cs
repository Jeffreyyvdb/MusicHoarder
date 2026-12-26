namespace MusicHoarder.Api.AppleMusic;

public interface IAppleMusicCatalogService
{
    /// <summary>Fuzzy artist+title search against the iTunes Search API (<c>entity=song</c>).</summary>
    Task<IReadOnlyList<AppleMusicCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default);

    /// <summary>Finds an album (collection) id by artist + album name (<c>entity=album</c>).</summary>
    Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default);

    /// <summary>Album search hits with collection + artist names (<c>entity=album</c>) so callers can
    /// verify the match instead of trusting result order. Throws <see cref="HttpRequestException"/> when
    /// iTunes did not answer, which says nothing about the album.</summary>
    Task<IReadOnlyList<AppleAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default);

    /// <summary>Fetches an album with its full tracklist (<c>GET /lookup?id=..&amp;entity=song</c>); null if not found.
    /// Throws <see cref="HttpRequestException"/> when iTunes did not answer.</summary>
    Task<AppleAlbumDetail?> GetAlbumAsync(string collectionId, CancellationToken ct = default);
}
