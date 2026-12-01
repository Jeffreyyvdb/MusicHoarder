using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

public sealed class LrcLibLyricsProvider(ILrcLibService lrcLib) : ILyricsProvider
{
    public string ModuleId => ProviderModuleIds.LyricsLrcLib;
    public string Name => "LRCLIB";
    public bool SupportsSyncedLyrics => true;

    public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default) =>
        lrcLib.FetchLyricsAsync(song, ct);
}
