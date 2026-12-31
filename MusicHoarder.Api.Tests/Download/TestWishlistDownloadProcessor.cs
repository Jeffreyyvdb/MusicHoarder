using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Assets;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Tests.Download;

internal static class TestWishlistDownloadProcessor
{
    public static WishlistDownloadProcessor Create(
        MutableOptionsMonitor<MusicEnricherOptions> options,
        IReadOnlyList<IDownloadProvider> providers,
        IMusicVideoDownloader? videos = null,
        MusicVideoChannel? videoChannel = null,
        IDownloadArtworkEmbedder? artwork = null,
        DownloadedSongRows? rows = null)
        => new(
            providers,
            new DownloadProgressTracker(),
            videos ?? new FakeMusicVideoDownloader(),
            videoChannel ?? new MusicVideoChannel(),
            artwork ?? new FakeDownloadArtworkEmbedder(),
            new AudioAssetRegistry(options, TimeProvider.System, NullLogger<AudioAssetRegistry>.Instance),
            rows ?? TestDownloadedSongRows.Create(),
            options,
            NullLogger<WishlistDownloadProcessor>.Instance,
            TestProviderChains.Downloads(options.CurrentValue, providers));
}
