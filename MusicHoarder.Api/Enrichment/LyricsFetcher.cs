using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Walks enabled <see cref="ILyricsProvider"/> modules in their runtime fallback priority order and
/// returns the first usable answer (instrumental, synced, or plain text). Returns
/// <see cref="LyricsFetchOutcome.NoneEnabled"/> when no eligible provider is turned on so callers
/// avoid poisoning songs with <see cref="LyricsStatus.NotFound"/> cooldowns.
/// </summary>
public sealed class LyricsFetcher(
    IEnumerable<ILyricsProvider> providers,
    IProviderRegistry providerRegistry) : ILyricsFetcher
{
    public async Task<LyricsFetchOutcome> FetchAsync(
        SongMetadata song, bool songHasNoLyrics, CancellationToken ct = default)
    {
        var ordered = await providerRegistry
            .GetEnabledAsync(ProviderCategory.Lyrics, providers, p => p.ModuleId, ct)
            .ConfigureAwait(false);

        var eligible = ordered
            .Where(p => songHasNoLyrics || p.SupportsSyncedLyrics)
            .ToList();

        if (eligible.Count == 0)
            return LyricsFetchOutcome.NoneEnabled;

        LyricsResult? fallback = null;
        foreach (var provider in eligible)
        {
            var result = await provider.FetchLyricsAsync(song, ct).ConfigureAwait(false);
            if (HasUsableAnswer(result))
                return LyricsFetchOutcome.Answered(result);
            fallback ??= result;
        }

        return LyricsFetchOutcome.Answered(fallback);
    }

    internal static bool HasUsableAnswer(LyricsResult? result) =>
        result is not null
        && (result.IsInstrumental
            || !string.IsNullOrWhiteSpace(result.SyncedLyrics)
            || !string.IsNullOrWhiteSpace(result.PlainLyrics));
}
