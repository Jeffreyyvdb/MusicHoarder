using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Jobs;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Download;

/// <summary>
/// Executes one queued quality-upgrade request: walk the configured provider chain (spotiflac, slskd,
/// …) in order, letting each <see cref="IUpgradeProvider"/> that could beat the target's current
/// quality search+download a strictly-better copy into the normal staging dir, stamp it with the
/// song's KNOWN identity (never the source's tags), and hand off to the pipeline as
/// <see cref="UpgradeRequestStatus.AwaitingIngest"/>. The scan→fingerprint stages then produce a
/// provisional row that <see cref="Soulseek.UpgradeMergeService"/> verifies (quality + same-recording
/// fingerprint) and swaps into the target. A request for the explicit edition asks for any copy of at
/// least the target's tier, and a download that is not proven explicit is deleted here, before ingest.
/// </summary>
public class QualityUpgradeService(
    MusicHoarderDbContext db,
    IEnumerable<IUpgradeProvider> upgradeProviders,
    IEnumerable<IDownloadProvider> downloadProviders,
    JobManager jobManager,
    IOwnerLookupService ownerLookup,
    IOptions<MusicEnricherOptions> enricherOptions,
    IExplicitEditionVerifier explicitVerifier,
    ILogger<QualityUpgradeService> logger,
    IProviderRegistry? providerRegistry = null)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<bool> ProcessRequestAsync(int requestId, CancellationToken ct)
    {
        // IgnoreQueryFilters: this runs in a background scope where the DbContext's tenant filter
        // resolves to Guid.Empty (no HTTP user), which would otherwise hide the owner's rows. Owner
        // scoping is applied explicitly below.
        var request = await db.UpgradeRequests
            .IgnoreQueryFilters()
            .Include(r => r.Song)
            .FirstOrDefaultAsync(r => r.Id == requestId && r.OwnerUserId == ownerLookup.OwnerUserId, ct);
        if (request is null || request.Status != UpgradeRequestStatus.Queued)
            return true;

        var song = request.Song;
        if (song is null || song.IsDeleted || song.IsSynthetic
            || string.IsNullOrWhiteSpace(song.Artist) || string.IsNullOrWhiteSpace(song.Title))
        {
            request.MarkTerminal(UpgradeRequestStatus.Failed, "song is not upgradeable (deleted, synthetic, or missing identity)");
            await db.SaveChangesAsync(ct);
            return true;
        }

        var stagingDir = enricherOptions.Value.DownloadDirectory;
        if (string.IsNullOrWhiteSpace(stagingDir))
        {
            request.MarkTerminal(UpgradeRequestStatus.Failed, "MusicEnricher:DownloadDirectory is not configured");
            await db.SaveChangesAsync(ct);
            return true;
        }

        // The bar a candidate must clear: the target's current tier + score, plus its duration so a
        // provider can sanity-check length. For a clean edit the bar is "the explicit original" instead.
        RejectCleanDownload? rejectClean = null;
        if (request.Goal == UpgradeGoal.ExplicitEdition)
        {
            var check = await db.CleanEditChecks
                .IgnoreQueryFilters()
                .Where(c => c.SongId == song.Id)
                .Select(c => new { c.Verdict, c.KeptClean })
                .FirstOrDefaultAsync(ct);
            if (check is null || check.Verdict is not (CleanEditVerdict.CleanMaster or CleanEditVerdict.MutedWords))
            {
                request.MarkTerminal(UpgradeRequestStatus.Cancelled, "the song is no longer found to be a clean edit");
                await db.SaveChangesAsync(ct);
                return true;
            }
            if (check.KeptClean)
            {
                request.MarkTerminal(UpgradeRequestStatus.Cancelled, "the clean edit was marked as kept");
                await db.SaveChangesAsync(ct);
                return true;
            }
            rejectClean = RejectCleanFor(song, check.Verdict);
        }
        var floor = new UpgradeFloor(
            AudioQuality.TierFor(song.Extension), AudioQuality.Score(song), song.DurationMs, rejectClean);

        // Providers in configured order that could actually beat the target (e.g. the lossless sidecar
        // opts out once the target is already lossless or lacks a released streaming identity).
        var hasStreamingIdentity = UpgradeEligibility.HasStreamingIdentity(song);
        var orderedUpgraders = (await UpgradeProviders.InOrderAsync(
                upgradeProviders, downloadProviders, enricherOptions.Value, providerRegistry, logger, ct))
            .Where(p => rejectClean is not null || !p.OnlyReplacesCleanEdits)
            .ToList();
        if (providerRegistry is not null && orderedUpgraders.Count == 0)
            return false;

        var capableProviders = orderedUpgraders
            .Where(p => p.CanUpgrade(floor))
            .ToList();
        var providers = capableProviders
            .Where(p => !p.RequiresStreamingIdentity || hasStreamingIdentity)
            .ToList();
        if (providers.Count == 0)
        {
            var reason = capableProviders.Count > 0 && !hasStreamingIdentity
                ? "song has no released streaming identity for the configured upgrade providers"
                : "no upgrade-capable provider can beat the current quality";
            request.MarkTerminal(UpgradeRequestStatus.NotFound, reason);
            await db.SaveChangesAsync(ct);
            return true;
        }

        // A provider that is down (or locked out of its service) is skipped, not failed: whatever the
        // ones after it say, the request ends Deferred so the auto-sweep offers the song again after a
        // short wait instead of the long cooldown.
        string? unavailableProvider = null;
        void EndWithoutFile(UpgradeRequestStatus status, string reason)
        {
            if (unavailableProvider is null)
                request.MarkTerminal(status, reason);
            else
                request.MarkTerminal(UpgradeRequestStatus.Deferred, $"{unavailableProvider} unavailable: {reason}");
        }

        try
        {
            request.MarkSearching();
            await db.SaveChangesAsync(ct);

            var req = new DownloadRequest(
                song.Artist!, song.Title!, song.Album, song.Isrc, song.DurationMs ?? 0,
                stagingDir, song.SpotifyId);

            string? lastError = null;
            foreach (var provider in providers)
            {
                ct.ThrowIfCancellationRequested();
                var result = await provider.DownloadBetterAsync(req, floor, ct);

                if (rejectClean is not null && result.Success && result.FilePath is not null
                    && await rejectClean(result.FilePath, ct) is { } rejection)
                    result = DownloadResult.Missing(rejection);

                // "Keep" may have been chosen while this was searching and downloading.
                if (rejectClean is not null && result.Success && result.FilePath is not null
                    && await db.CleanEditChecks.IgnoreQueryFilters().AnyAsync(c => c.SongId == song.Id && c.KeptClean, ct))
                {
                    DeleteDownload(result.FilePath);
                    request.MarkTerminal(UpgradeRequestStatus.Cancelled, "the clean edit was marked as kept");
                    await db.SaveChangesAsync(ct);
                    return true;
                }

                if (result.Success && result.FilePath is not null)
                {
                    // Stamp the KNOWN identity so scan+enrichment read the authoritative tags — the
                    // source file may carry anything.
                    DownloadTagWriter.Stamp(
                        result.FilePath, song.Artist!, song.Title!, song.Album, result.Isrc ?? song.Isrc, logger);
                    request.CandidateInfoJson = JsonSerializer.Serialize(new
                    {
                        provider = provider.Name,
                        file = Path.GetFileName(result.FilePath),
                    }, JsonOpts);
                    request.MarkAwaitingIngest(result.FilePath.Replace('\\', '/'));
                    await db.SaveChangesAsync(ct);

                    if (jobManager.TryStartJobUnlessPaused(JobType.Scan, out var scanJobId))
                        logger.LogInformation("Upgrade {RequestId} triggered scan {JobId}", requestId, scanJobId);
                    logger.LogInformation(
                        "Upgrade {RequestId} downloaded a better copy of song {SongId} '{Artist} - {Title}' via {Provider}",
                        requestId, song.Id, LogSanitizer.ForLog(song.Artist), LogSanitizer.ForLog(song.Title), provider.Name);
                    return true;
                }

                lastError = result.Error;
                if (result.Unavailable)
                {
                    unavailableProvider ??= provider.Name;
                    continue;
                }
                // A transient Error (not "not found") stops the chain: a flaky provider shouldn't burn
                // the next one's quota. The next sweep re-queues nothing automatically — the auto-sweep
                // cooldown governs retries.
                if (!result.NotFound)
                {
                    EndWithoutFile(UpgradeRequestStatus.Failed, result.Error ?? $"{provider.Name} error");
                    await db.SaveChangesAsync(ct);
                    return true;
                }
            }

            EndWithoutFile(UpgradeRequestStatus.NotFound, lastError ?? "no better copy found in any provider");
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ExplicitCheckUnavailableException ex)
        {
            // Nothing is known about the copy that was found, so the song is offered again soon.
            request.MarkTerminal(UpgradeRequestStatus.Deferred, ex.Message);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Upgrade request {RequestId} failed", requestId);
            EndWithoutFile(UpgradeRequestStatus.Failed, ex.Message);
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return true;
    }

    /// <summary>The check for one request. It remembers what passed, and deletes any file that did not.</summary>
    private RejectCleanDownload RejectCleanFor(SongMetadata song, CleanEditVerdict found)
    {
        var passed = new HashSet<string>(StringComparer.Ordinal);
        return async (path, ct) =>
        {
            if (passed.Contains(path))
                return null;
            try
            {
                var reason = await explicitVerifier.RejectReasonAsync(song, found, path, ct);
                if (reason is null)
                    passed.Add(path);
                else
                    logger.LogInformation("Turned down a download for song {SongId}: {Reason}", song.Id, reason);
                return reason;
            }
            finally
            {
                if (!passed.Contains(path))
                    DeleteDownload(path);
            }
        };
    }

    private void DeleteDownload(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to delete rejected download {Path}", LogSanitizer.ForLog(path));
        }
    }
}
