using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

public sealed class AppleMusicLyricsProvider(IAppleMusicLyricsService appleMusic) : ILyricsProvider
{
    public string ModuleId => ProviderModuleIds.LyricsAppleMusic;
    public string Name => "AppleMusic";
    public bool SupportsSyncedLyrics => true;

    public Task<LyricsResult?> FetchLyricsAsync(SongMetadata song, CancellationToken ct = default) =>
        appleMusic.FetchLyricsAsync(song, ct);
}
