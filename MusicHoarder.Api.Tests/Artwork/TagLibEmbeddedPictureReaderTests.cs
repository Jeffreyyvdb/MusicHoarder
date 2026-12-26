using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Tests.Artwork;

/// <summary>
/// Exercises the real TagLib-backed reader against temp copies of the committed silent fixtures
/// (TagLib hits the real filesystem). Pictures are seeded in-test so no new binary fixture is needed.
/// </summary>
public class TagLibEmbeddedPictureReaderTests : TempFixtureTests
{
    private readonly TagLibEmbeddedPictureReader reader = new(NullLogger<TagLibEmbeddedPictureReader>.Instance);

    [Fact]
    public void ReadFront_ReturnsNull_WhenNoEmbeddedPicture()
    {
        var path = CopyFixture("silence.mp3");
        Assert.Null(reader.ReadFront(path));
        Assert.True(reader.HasNoPicture(path));
        Assert.False(reader.HasNoPicture(path + ".missing"));
    }

    [Fact]
    public void ReadFront_PrefersFrontCover_OverOtherPictures()
    {
        var path = CopyFixture("silence.mp3");
        var other = new byte[] { 1, 1, 1 };
        var front = new byte[] { 2, 2, 2 };
        EmbedPictures(path,
        [
            (other, "image/png", TagLib.PictureType.Other),
            (front, "image/png", TagLib.PictureType.FrontCover),
        ]);

        Assert.Equal(front, reader.ReadFront(path)!.Data);
    }

    private static void EmbedPictures(string path, (byte[] Bytes, string Mime, TagLib.PictureType Type)[] pictures)
    {
        using var file = TagLib.File.Create(path);
        file.Tag.Pictures = pictures
            .Select(p => (TagLib.IPicture)new TagLib.Picture(new TagLib.ByteVector(p.Bytes))
            {
                MimeType = p.Mime,
                Type = p.Type,
            })
            .ToArray();
        file.Save();
    }
}
