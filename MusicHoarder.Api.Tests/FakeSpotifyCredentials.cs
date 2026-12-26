using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests;

/// <summary>Resolves to the given Spotify app credentials, or to none.</summary>
internal sealed class FakeSpotifyCredentials(string? clientId = null, string? clientSecret = null)
    : ISpotifyAppCredentialsProvider
{
    public Task<(string? ClientId, string? ClientSecret)> ResolveAsync(CancellationToken ct = default) =>
        Task.FromResult((clientId, clientSecret));
}
