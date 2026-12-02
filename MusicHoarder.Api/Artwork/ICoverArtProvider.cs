namespace MusicHoarder.Api.Artwork;

/// <summary>
/// A single external album-cover source (Spotify, Cover Art Archive, Deezer, Apple Music/iTunes).
/// Registered in DI and enabled/ordered at runtime by <see cref="Providers.IProviderRegistry"/>.
/// </summary>
public interface ICoverArtProvider
{
    string ModuleId { get; }

    /// <summary>Stable source tag stored on <see cref="FetchedCoverArt"/> and write events: spotify | coverartarchive | deezer | itunes.</summary>
    string Source { get; }

    bool CanHandle(ExternalCoverArtQuery query);

    Task<FetchedCoverArt?> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default);
}
