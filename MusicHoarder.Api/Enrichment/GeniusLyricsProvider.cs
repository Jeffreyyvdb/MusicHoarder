using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

public sealed class GeniusLyricsProvider(IGeniusLyricsService genius) : ILyricsProvider
{
    public string ModuleId => ProviderModuleIds.LyricsGenius;
    public string Name => "Genius";
    public bool SupportsSyncedLyrics => false;

    public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default) =>
        genius.FetchLyricsAsync(song, ct);
}
