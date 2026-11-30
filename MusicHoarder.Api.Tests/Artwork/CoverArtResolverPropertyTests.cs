using System.IO.Abstractions.TestingHelpers;
using CsCheck;
using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Tests.Artwork;

public class CoverArtResolverPropertyTests
{
    private const string Track = "/music/Album/track.mp3";

    /// <summary>Raster formats by their leading bytes, and what an embedded picture in that format is served as.</summary>
    private static readonly (byte[] Magic, string? ContentType)[] Formats =
    [
        ([0xFF, 0xD8, 0xFF], "image/jpeg"),
        ([0x89, 0x50, 0x4E, 0x47], "image/png"),
        ("RIFF\0\0\0\0WEBP"u8.ToArray(), "image/webp"),
        ("GIF89a"u8.ToArray(), "image/gif"),
        ("<svg"u8.ToArray(), null),
        ("<!DOCTYPE html>"u8.ToArray(), null),
    ];

    [Fact]
    [Trait("Regression", "3ed0745b")]
    public void An_embedded_cover_is_served_with_the_type_its_bytes_have_whatever_the_tag_claims()
    {
        Gen.Select(Gen.Int[0, Formats.Length - 1], Gen.Byte.Array[0, 16],
                Gen.OneOf<string?>(null, "", "image/svg+xml", "text/html", "image/png", "image/jpeg", "application/octet-stream"))
            .Sample((format, tail, tagMime) =>
            {
                var (magic, expected) = Formats[format];
                var fs = new MockFileSystem(new Dictionary<string, MockFileData> { [Track] = new("audio") });
                var resolver = new CoverArtResolver(fs, new StubReader(new EmbeddedPicture([.. magic, .. tail], tagMime!)));

                Assert.Equal(expected, resolver.Resolve(Track)?.ContentType);
            });
    }

    private sealed class StubReader(EmbeddedPicture picture) : IEmbeddedPictureReader
    {
        public EmbeddedPicture? ReadFront(string filePath) => picture;
    }
}
