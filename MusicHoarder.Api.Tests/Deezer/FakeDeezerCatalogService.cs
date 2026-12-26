using MusicHoarder.Api.Deezer;

namespace MusicHoarder.Api.Tests.Deezer;

/// <summary>
/// Configurable in-memory <see cref="IDeezerCatalogService"/> test double. Only the members a test
/// exercises need to be set; the rest return empty/null defaults.
/// </summary>
public sealed class FakeDeezerCatalogService : IDeezerCatalogService
{
    public Dictionary<string, DeezerPlaylistSummary> Playlists { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<DeezerPlaylistTrack>> PlaylistTracks { get; } = new(StringComparer.Ordinal);

    /// <summary>Playlist ids whose tracklist fetch simulates a mid-run page failure (IsComplete = false).</summary>
    public HashSet<string> IncompletePlaylistTracks { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, DeezerCatalogTrack> TracksById { get; } = new(StringComparer.Ordinal);
    public List<DeezerArtistCandidate> ArtistSearchResults { get; } = [];
    public Dictionary<string, DeezerAlbumDetail> Albums { get; } = new(StringComparer.Ordinal);

    /// <summary>An artist's catalog listing by artist id; an id mapped to null simulates an unreadable listing.</summary>
    public Dictionary<string, List<DeezerArtistRelease>?> ArtistReleases { get; } = new(StringComparer.Ordinal);

    public Task<DeezerCatalogTrack?> LookupByIsrcAsync(string isrc, CancellationToken ct = default) =>
        Task.FromResult<DeezerCatalogTrack?>(null);

    public List<DeezerCatalogTrack> SearchResults { get; } = [];

    /// <summary>Thrown by search when set, as a transport failure would.</summary>
    public Exception? SearchFailure { get; set; }

    /// <summary>The fresh preview URL per track id.</summary>
    public Dictionary<string, string> PreviewUrls { get; } = new(StringComparer.Ordinal);

    public int PreviewUrlReads { get; private set; }

    public Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, CancellationToken ct = default) =>
        SearchTracksAsync(query, 10, ct);

    public Task<IReadOnlyList<DeezerCatalogTrack>> SearchTracksAsync(string query, int limit, CancellationToken ct = default)
    {
        if (SearchFailure is not null)
            throw SearchFailure;
        return Task.FromResult<IReadOnlyList<DeezerCatalogTrack>>(SearchResults.Take(limit).ToList());
    }

    public Task<string?> GetPreviewUrlAsync(string id, CancellationToken ct = default)
    {
        PreviewUrlReads++;
        return Task.FromResult(PreviewUrls.GetValueOrDefault(id));
    }

    /// <summary>Thrown by a lookup by id when set, as a transport failure or rate limit would.</summary>
    public Exception? LookupFailure { get; set; }

    /// <summary>Awaited before each lookup by id, so a test can hold concurrent lookups at that point.</summary>
    public Func<Task>? BeforeLookup { get; set; }

    public async Task<DeezerCatalogTrack?> LookupByIdAsync(string id, CancellationToken ct = default)
    {
        if (BeforeLookup is not null) await BeforeLookup();
        if (LookupFailure is { } failure) throw failure;
        return TracksById.GetValueOrDefault(id);
    }

    public Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumCandidatesAsync(string artist, string album, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeezerAlbumCandidate>>([]);

    public Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistCandidatesAsync(string name, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeezerArtistCandidate>>(ArtistSearchResults);

    public List<DeezerAlbumCandidate> AlbumSearchResults { get; } = [];

    /// <summary>Thrown by the artist, album, top-track and release reads when set, as a transport failure would.</summary>
    public Exception? ArtistSearchFailure { get; set; }
    public Exception? AlbumSearchFailure { get; set; }
    public Exception? TopTracksFailure { get; set; }
    public Exception? ReleasesFailure { get; set; }
    public Exception? AlbumFailure { get; set; }
    public Exception? ArtistFailure { get; set; }

    /// <summary>An artist's top tracks by artist id; an id mapped to null simulates an unreadable listing.</summary>
    public Dictionary<string, List<DeezerCatalogTrack>?> TopTracks { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<DeezerArtistCandidate>> SearchArtistsAsync(string query, int limit, CancellationToken ct = default) =>
        ArtistSearchFailure is { } failure
            ? Task.FromException<IReadOnlyList<DeezerArtistCandidate>>(failure)
            : Task.FromResult<IReadOnlyList<DeezerArtistCandidate>>(ArtistSearchResults.Take(limit).ToList());

    public Task<IReadOnlyList<DeezerAlbumCandidate>> SearchAlbumsAsync(string query, int limit, CancellationToken ct = default) =>
        AlbumSearchFailure is { } failure
            ? Task.FromException<IReadOnlyList<DeezerAlbumCandidate>>(failure)
            : Task.FromResult<IReadOnlyList<DeezerAlbumCandidate>>(AlbumSearchResults.Take(limit).ToList());

    public Task<IReadOnlyList<DeezerCatalogTrack>?> GetArtistTopTracksAsync(string artistId, int limit, CancellationToken ct = default) =>
        TopTracksFailure is { } failure
            ? Task.FromException<IReadOnlyList<DeezerCatalogTrack>?>(failure)
            : Task.FromResult<IReadOnlyList<DeezerCatalogTrack>?>(
                TopTracks.TryGetValue(artistId, out var tracks) ? tracks?.Take(limit).ToList() : []);

    /// <summary>Awaited before each artist read, so a test can hold two requests at that point.</summary>
    public Func<Task>? BeforeArtistRead { get; set; }

    public async Task<DeezerArtistCandidate?> GetArtistAsync(string artistId, CancellationToken ct = default)
    {
        if (BeforeArtistRead is not null) await BeforeArtistRead();
        if (ArtistFailure is { } failure) throw failure;
        return ArtistSearchResults.FirstOrDefault(a => a.Id == artistId);
    }

    public Task<IReadOnlyList<DeezerArtistRelease>?> GetArtistReleasesAsync(string artistId, CancellationToken ct = default) =>
        ReleasesFailure is { } failure
            ? Task.FromException<IReadOnlyList<DeezerArtistRelease>?>(failure)
            : Task.FromResult<IReadOnlyList<DeezerArtistRelease>?>(
                ArtistReleases.TryGetValue(artistId, out var releases) ? releases : []);

    public Task<string?> SearchAlbumIdAsync(string artist, string album, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    /// <summary>Awaited before each album read, so a test can hold two requests at that point.</summary>
    public Func<Task>? BeforeAlbumRead { get; set; }

    public async Task<DeezerAlbumDetail?> GetAlbumAsync(string albumId, CancellationToken ct = default)
    {
        if (BeforeAlbumRead is not null) await BeforeAlbumRead();
        if (AlbumFailure is { } failure) throw failure;
        return Albums.GetValueOrDefault(albumId);
    }

    public Task<DeezerPlaylistSummary?> GetPlaylistAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(Playlists.GetValueOrDefault(id));

    public Task<DeezerPlaylistTracksResult> GetPlaylistTracksAsync(string id, CancellationToken ct = default)
    {
        IReadOnlyList<DeezerPlaylistTrack> tracks = PlaylistTracks.GetValueOrDefault(id) ?? [];
        return Task.FromResult(new DeezerPlaylistTracksResult(tracks, IsComplete: !IncompletePlaylistTracks.Contains(id)));
    }
}

/// <summary>Configurable <see cref="MusicHoarder.Api.Spotify.ISpotifyIsrcResolver"/> — maps ISRC → Spotify track id.</summary>
public sealed class FakeSpotifyIsrcResolver : MusicHoarder.Api.Spotify.ISpotifyIsrcResolver, MusicHoarder.Api.Spotify.ISpotifyIsrcSession
{
    public Dictionary<string, string> ByIsrc { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) =>
        Task.FromResult(isrc is not null ? ByIsrc.GetValueOrDefault(isrc) : null);

    public Task<MusicHoarder.Api.Spotify.SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<MusicHoarder.Api.Spotify.ISpotifyIsrcSession> CreateSessionAsync(CancellationToken ct = default) =>
        Task.FromResult<MusicHoarder.Api.Spotify.ISpotifyIsrcSession>(this);
}
