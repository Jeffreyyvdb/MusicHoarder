namespace MusicHoarder.Api.Artwork;

public sealed record ArtistImageCandidate(string Url, string? UrlLarge, string Source);

/// <summary>
/// A single external artist-portrait source (Spotify, Deezer). Registered in DI and
/// enabled/ordered at runtime by <see cref="Providers.IProviderRegistry"/>.
/// </summary>
public interface IArtistImageProvider
{
    string ModuleId { get; }
    string Source { get; }
    Task<ArtistImageCandidate?> FetchAsync(string artistName, CancellationToken ct = default);
}
