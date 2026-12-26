using System.Runtime.ExceptionServices;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Walks enabled <see cref="ILyricsProvider"/> modules in their runtime fallback priority order.
/// Synced lyrics always win immediately in priority order; a higher-priority plain-text result is
/// kept as fallback while any later synced-capable provider (e.g. Apple Music after LRCLIB) is still
/// asked for synced lyrics. Returns <see cref="LyricsFetchOutcome.NoneEnabled"/> when no eligible
/// provider is turned on so callers avoid poisoning songs with <see cref="LyricsStatus.NotFound"/>
/// cooldowns. A provider that throws does not stop the others; its error is thrown when none of them
/// found anything, since "no lyrics anywhere" is then not known.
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

        LyricsResult? bestPlain = null;
        LyricsResult? bestNonAnswer = null;
        ExceptionDispatchInfo? failure = null;

        foreach (var provider in eligible)
        {
            // Once a higher-priority provider has already returned plain lyrics, a lower-priority
            // plain-only provider (e.g. Genius) cannot upgrade it — only synced-capable providers can.
            if (bestPlain is not null && !provider.SupportsSyncedLyrics)
                continue;

            LyricsResult? result;
            try
            {
                result = await provider.FetchLyricsAsync(song, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
                continue;
            }
            if (result is null)
                continue;

            if (!string.IsNullOrWhiteSpace(result.SyncedLyrics))
                return LyricsFetchOutcome.Answered(result);

            // On an initial fetch, an instrumental verdict is terminal unless an earlier provider
            // already supplied plain words. On a plain-only recheck we keep asking remaining
            // synced-capable providers before falling back to an instrumental verdict.
            if (result.IsInstrumental && songHasNoLyrics && bestPlain is null)
                return LyricsFetchOutcome.Answered(result);

            if (!string.IsNullOrWhiteSpace(result.PlainLyrics))
                bestPlain ??= result;
            else
                bestNonAnswer ??= result;
        }

        var best = bestPlain ?? bestNonAnswer;
        if (best is null)
            failure?.Throw();
        return LyricsFetchOutcome.Answered(best);
    }
}
