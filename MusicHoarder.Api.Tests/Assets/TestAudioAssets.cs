using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Assets;

internal static class TestAudioAssets
{
    public static AudioAssetRegistry Registry(IOptions<MusicEnricherOptions> options)
        => new(new MutableOptionsMonitor<MusicEnricherOptions>(options.Value), TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance);
}
