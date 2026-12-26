using Microsoft.Extensions.Options;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Soulseek;

/// <summary>
/// Downloads a track from the Soulseek network via a user-operated slskd instance. Searches, elects
/// the best candidates (<see cref="SlskdCandidateSelector"/>), and fetches them via
/// <see cref="SlskdFileFetcher"/> — trying the next-best peer when one stalls or errors. The
/// finished file lands in the request's destination (the normal download staging dir), so the
/// caller's tag-stamp + scan pipeline applies unchanged.
/// <para>
/// Unconfigured or no acceptable result ⇒ <see cref="DownloadResult.Missing"/> so the provider chain
/// falls through (e.g. to yt-dlp). Only a transport-level slskd failure returns
/// <see cref="DownloadResult.Failed"/>, which stops the chain — a flaky slskd shouldn't silently burn
/// the fallback provider's quota on every track.
/// </para>
/// <para>
/// Also an <see cref="IUpgradeProvider"/>: for quality upgrades it runs the same search but keeps only
/// candidates <em>strictly better</em> than the target's current quality (peers may hold FLAC or a
/// higher-bitrate copy), so it never re-downloads an equal/worse file just to have the merge reject it.
/// </para>
/// </summary>
public class SlskdDownloadProvider(
    SlskdFileFetcher fetcher,
    IOptionsMonitor<SlskdOptions> options,
    ILogger<SlskdDownloadProvider> logger,
    IProviderRegistry? providerRegistry = null) : IDownloadProvider, IUpgradeProvider
{
    public string Name => "slskd";

    private bool HasRuntimeConnection(SlskdOptions opts) =>
        providerRegistry is not null ? opts.HasConnection : opts.IsConfigured;

    public Task<DownloadResult> DownloadAsync(DownloadRequest req, CancellationToken ct) =>
        SearchAndFetchAsync(req, floor: null, ct);

    // --- IUpgradeProvider ---------------------------------------------------------------------

    /// <summary>Soulseek can beat any target when configured — peers may hold a higher-tier or
    /// higher-bitrate copy; the actual "is it better" filtering happens per-candidate below.</summary>
    public bool CanUpgrade(UpgradeFloor floor) => HasRuntimeConnection(options.CurrentValue);

    public Task<DownloadResult> DownloadBetterAsync(
        DownloadRequest req, UpgradeFloor floor, CancellationToken ct) =>
        SearchAndFetchAsync(req, floor, ct);

    private async Task<DownloadResult> SearchAndFetchAsync(
        DownloadRequest req, UpgradeFloor? floor, CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!HasRuntimeConnection(opts))
            return DownloadResult.Missing("slskd not configured");

        try
        {
            var responses = await fetcher.SearchAsync(BuildSearchQuery(req.Artist, req.Title), ct);
            var candidates = SlskdCandidateSelector.Select(responses, req.Title, req.DurationMs, opts);

            // Retry pass: some peers only share album folders whose paths carry the album name but
            // abbreviate the track title. An artist+album search surfaces those; the selector's
            // title-token filter still picks the right file out of the folder.
            if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(req.Album))
            {
                responses = await fetcher.SearchAsync(BuildSearchQuery(req.Artist, req.Album!), ct);
                candidates = SlskdCandidateSelector.Select(responses, req.Title, req.DurationMs, opts);
            }

            if (floor is { } upgradeFloor)
            {
                candidates = FilterStrictlyBetter(candidates, upgradeFloor);
                if (upgradeFloor.RejectClean is not null)
                    candidates = PreferExplicitLabels(candidates, req);
            }

            if (candidates.Count == 0)
            {
                if (floor is not null)
                    return DownloadResult.Missing(floor.Value.RejectClean is not null
                        ? "no copy of the explicit version found on Soulseek"
                        : "no strictly better copy found on Soulseek");

                logger.LogInformation("slskd found no acceptable candidate for '{Artist} - {Title}'",
                    LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title));
                return DownloadResult.Missing("no acceptable Soulseek result");
            }

            string? lastError = null;
            foreach (var candidate in candidates.Take(Math.Max(1, opts.MaxCandidateAttempts)))
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await fetcher.FetchCandidateAsync(candidate, req.DestinationDirectory, ct);
                if (outcome.Success)
                {
                    if (floor?.RejectClean is { } rejectClean && outcome.FilePath is not null
                        && await rejectClean(outcome.FilePath, ct) is { } rejection)
                    {
                        lastError = rejection;
                        continue;
                    }
                    if (floor is not null)
                    {
                        logger.LogInformation("slskd upgrade candidate for '{Artist} - {Title}' from {Username} ({Size} bytes)",
                            LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title),
                            LogSanitizer.ForLog(candidate.Username), candidate.File.Size);
                    }
                    else
                    {
                        logger.LogInformation("slskd downloaded '{Artist} - {Title}' from {Username} ({Size} bytes)",
                            LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title),
                            LogSanitizer.ForLog(candidate.Username), candidate.File.Size);
                    }
                    return outcome;
                }
                lastError = outcome.Error;
            }

            // Candidates existed but none delivered (busy queues, dead peers). NotFound —
            // not a slskd fault — so the chain may fall through and the sweep can retry later.
            return DownloadResult.Missing(lastError ?? "all Soulseek candidates failed");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ExplicitCheckUnavailableException)
        {
            if (floor is not null)
            {
                logger.LogWarning(ex, "slskd upgrade search failed for '{Artist} - {Title}'",
                    LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title));
            }
            else
            {
                logger.LogWarning(ex, "slskd download failed for '{Artist} - {Title}'",
                    LogSanitizer.ForLog(req.Artist), LogSanitizer.ForLog(req.Title));
            }
            return ex is HttpRequestException
                ? DownloadResult.ProviderUnavailable(ex.Message)
                : DownloadResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Keeps only candidates strictly better than <paramref name="floor"/>: at least the target's codec
    /// tier (a fatter lossy file never replaces lossless) AND a higher <see cref="AudioQuality.Score"/>
    /// (equal-tier candidates must beat the target's bitrate; any do when replacing a clean edit). Advertised bitrates can lie — the merge
    /// re-verifies against real file facts — but this keeps obviously-worthless downloads off the wire.
    /// </summary>
    internal static IReadOnlyList<SlskdCandidate> FilterStrictlyBetter(
        IReadOnlyList<SlskdCandidate> candidates, UpgradeFloor floor) =>
        candidates
            .Where(c => floor.IsClearedBy(c.File.NormalizedExtension, c.File.BitRate))
            .ToList();

    /// <summary>
    /// For a clean edit's replacement: drops files whose path says they are a clean edit too, and tries the
    /// ones that say "explicit" first. Labels only save downloads; the audio check decides.
    /// </summary>
    internal static IReadOnlyList<SlskdCandidate> PreferExplicitLabels(
        IReadOnlyList<SlskdCandidate> candidates, DownloadRequest req) =>
        candidates
            .Where(c => !CleanEditLabel.IsUnrequestedCleanEdit(c.File.Filename, $"{req.Artist} {req.Album}", req.Title))
            .OrderByDescending(c => c.File.Filename.Contains("explicit", StringComparison.OrdinalIgnoreCase))
            .ToList();

    internal static string BuildSearchQuery(string artist, string term) =>
        SoulseekSearchQuery.Build(artist, term);
}
