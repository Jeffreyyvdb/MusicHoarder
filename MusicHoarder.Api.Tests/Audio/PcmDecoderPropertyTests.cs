using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Audio;

public sealed class PcmDecoderPropertyTests : IDisposable
{
    private const int LibraryCap = 4;
    private const int ShareCap = 2;
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("pcm-decoder-prop-");

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    [Trait("Regression", "45df118c")]
    public void Share_link_decodes_never_take_a_slot_from_the_library_pool()
    {
        var ffmpeg = Path.Combine(root.FullName, "ffmpeg");
        File.WriteAllText(ffmpeg, "#!/bin/sh\nexec sleep 60\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Gen.OneOf(DecodePool.Library, DecodePool.Share).Array[1, 10].Sample(pools =>
        {
            var decoder = new FfmpegPcmDecoder(
                Microsoft.Extensions.Options.Options.Create(new MusicEnricherOptions
                {
                    FfmpegPath = ffmpeg,
                    StreamDecodeConcurrency = LibraryCap,
                    ShareStreamDecodeConcurrency = ShareCap,
                }),
                NullLogger<FfmpegPcmDecoder>.Instance);
            var open = new List<Stream>();
            try
            {
                var held = new Dictionary<DecodePool, int> { [DecodePool.Library] = 0, [DecodePool.Share] = 0 };
                foreach (var pool in pools)
                {
                    var stream = decoder.Open("/music/song.opus", 0, pool);
                    var cap = pool == DecodePool.Share ? ShareCap : LibraryCap;
                    Assert.Equal(held[pool] < cap, stream is not null);
                    if (stream is null) continue;
                    open.Add(stream);
                    held[pool]++;
                }
            }
            finally
            {
                open.ForEach(stream => stream.Dispose());
            }
        }, iter: 25);
    }
}
