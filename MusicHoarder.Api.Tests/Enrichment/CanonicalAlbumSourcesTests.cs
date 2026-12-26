using MusicHoarder.Api.Enrichment.AlbumTracklist;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class CanonicalAlbumSourcesTests
{
    [Fact]
    public void Parse_ReadsThePersistedWireFormat()
    {
        // The historical on-disk shape: PascalCase names, numeric enum values.
        var parsed = CanonicalAlbumSources.Parse(
            """[{"Provider":2,"AlbumId":"rel-1","TrackCount":4,"InWinningCluster":true}]""");

        var only = Assert.Single(parsed);
        Assert.Equal((EnrichmentProvider)2, only.Provider);
        Assert.Equal("rel-1", only.AlbumId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-json")]
    public void Parse_EmptyOrMalformedPayload_ReadsAsNoSources(string? json)
    {
        Assert.Empty(CanonicalAlbumSources.Parse(json));
    }

    [Fact]
    public void WinningProviderNames_ReturnsDistinctWinnersOnly()
    {
        var json = CanonicalAlbumSources.Serialize(
        [
            new(EnrichmentProvider.MusicBrainzWeb, "a", 10, InWinningCluster: true),
            new(EnrichmentProvider.MusicBrainzWeb, "b", 10, InWinningCluster: true),
            new(EnrichmentProvider.Deezer, "c", 10, InWinningCluster: true),
            new(EnrichmentProvider.SpotifyAPI, "d", 9, InWinningCluster: false),
        ]);

        Assert.Equal(["MusicBrainzWeb", "Deezer"], CanonicalAlbumSources.WinningProviderNames(json));
    }
}
