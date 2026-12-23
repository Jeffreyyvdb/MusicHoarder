using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Tests.Artwork;

public sealed class CoverThumbnailSizeLimitTests : IDisposable
{
    private readonly string _dir =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mh-thumb-bound-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public async Task GetThumbnail_OversizedFolderCover_ReturnsNull()
    {
        var path = Path.Combine(_dir, "cover.png");
        await File.WriteAllBytesAsync(path, BlackPng(6000, 6000));

        var thumb = await Service().GetThumbnailAsync(
            new ResolvedCover { FilePath = path, ContentType = "image/png" }, path, 128);

        Assert.Null(thumb);
    }

    [Fact]
    public async Task GetThumbnail_OversizedEmbeddedCover_ReturnsNull()
    {
        var bytes = BlackPng(6000, 6000);
        Assert.True(bytes.Length < 1_000_000, $"fixture is {bytes.Length} bytes");

        var thumb = await Service().GetThumbnailAsync(
            new ResolvedCover { Bytes = bytes, ContentType = "image/png" }, Path.Combine(_dir, "song.flac"), 128);

        Assert.Null(thumb);
    }

    [Fact]
    public async Task GetThumbnail_OrdinaryLargeCover_ProducesWebp()
    {
        var path = Path.Combine(_dir, "ordinary.png");
        await File.WriteAllBytesAsync(path, BlackPng(3000, 3000));

        var thumb = await Service().GetThumbnailAsync(
            new ResolvedCover { FilePath = path, ContentType = "image/png" }, path, 128);

        Assert.NotNull(thumb);
        Assert.Equal("image/webp", thumb.ContentType);
        Assert.True(File.Exists(thumb.FilePath));
    }

    private CoverThumbnailService Service() =>
        new(Path.Combine(_dir, "cache"), NullLogger<CoverThumbnailService>.Instance);

    /// <summary>A valid all-black RGB PNG, written row by row so the fixture itself never holds the pixels.</summary>
    private static byte[] BlackPng(int width, int height)
    {
        using var idat = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            for (var y = 0; y < height; y++)
                zlib.Write(row);
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bits per channel
        ihdr[9] = 2; // RGB

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idat.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, string type, byte[] data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        png.Write(word);
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        png.Write(body);

        var crc = 0xFFFFFFFFu;
        foreach (var b in body)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        png.Write(word);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
