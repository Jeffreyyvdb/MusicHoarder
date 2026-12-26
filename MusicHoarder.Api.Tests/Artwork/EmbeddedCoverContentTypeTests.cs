using System.IO.Abstractions.TestingHelpers;
using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Tests.Artwork;

public class EmbeddedCoverContentTypeTests
{
    private const string Track = "/music/Album/track.mp3";

    [Fact]
    public void Resolve_DropsEmbeddedPicture_WhenBytesAreNotARasterImage_EvenIfTagSaysImage()
    {
        var svg = System.Text.Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>1</script></svg>");
        var fs = new MockFileSystem(new Dictionary<string, MockFileData> { [Track] = new("audio") });
        var resolver = new CoverArtResolver(fs, new FixedEmbeddedPictureReader(new EmbeddedPicture(svg, "image/svg+xml")));

        Assert.Null(resolver.Resolve(Track));
    }
}
