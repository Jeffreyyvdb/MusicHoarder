using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Download;

/// <summary>
/// The download-provider order in the configuration (<c>MusicEnricher:DownloadProviders</c>, falling back
/// to the legacy single <c>DownloadProvider</c>). The provider modules take their default order from it.
/// </summary>
public static class DownloadProviderChain
{
    /// <summary>The ordered provider names: <see cref="MusicEnricherOptions.DownloadProviders"/> when set,
    /// else the single legacy <see cref="MusicEnricherOptions.DownloadProvider"/>.</summary>
    public static IReadOnlyList<string> Names(MusicEnricherOptions opts) =>
        opts.DownloadProviders is { Length: > 0 } ? opts.DownloadProviders : [opts.DownloadProvider];
}
