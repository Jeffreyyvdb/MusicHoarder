using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

/// <summary>
/// The catalog body readers on their own, from raw JSON — no transport, cache or options.
/// The field-by-field mapping is pinned through the service in
/// <see cref="SpotifyCatalogResponseParsingTests"/>; these cover what only shows with the
/// readers side by side.
/// </summary>
public class SpotifyCatalogJsonTests
{
    [Theory]
    [InlineData("""[{"type":"P","text":"℗ p"},{"type":"C","text":"© c"}]""", "© c")]
    [InlineData("""[{"type":"c","text":" © lower "}]""", "© lower")]
    [InlineData("""[{"type":"P","text":"℗ p"}]""", "℗ p")]
    [InlineData("""[{"type":"C","text":"  "},{"type":"P","text":"℗ p"}]""", "℗ p")]
    [InlineData("""[{"text":"untyped"},{"type":"P","text":"℗ p"}]""", "untyped")]
    [InlineData("""[{"type":"C","text":"© first"},{"type":"C","text":"© second"}]""", "© first")]
    [InlineData("""[]""", null)]
    [InlineData("""{"type":"C","text":"© not a list"}""", null)]
    public void AlbumCopyright_PrefersTheCopyrightLine_ElseTheFirstNonBlankLine(string copyrights, string? expected)
    {
        var album = SpotifyCatalogJson.ParseAlbum($$"""{"id":"a","copyrights":{{copyrights}}}""");

        Assert.Equal(expected, album!.Copyright);
    }
}
