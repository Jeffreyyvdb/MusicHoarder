using MusicHoarder.Api.Endpoints;

namespace MusicHoarder.Api.Tests.Endpoints;

public class FrontendUrlResolverTests
{
    [Fact]
    public void NormalizePublicBaseUrl_trims_whitespace_and_a_trailing_slash()
    {
        Assert.Equal("", FrontendUrlResolver.NormalizePublicBaseUrl(null));
        Assert.Equal("", FrontendUrlResolver.NormalizePublicBaseUrl("  "));
        Assert.Equal("https://music.example.com", FrontendUrlResolver.NormalizePublicBaseUrl(" https://music.example.com/ "));
    }
}
