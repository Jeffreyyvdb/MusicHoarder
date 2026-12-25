using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.CleanEdits;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Download;

/// <summary>
/// One pass of the automatic clean-edit replacement: keeps the library's clean-edit check up to date, and
/// queues each song it found to be a clean edit for the explicit original, through the same request →
/// worker → merge pipeline as a quality upgrade (<see cref="UpgradeGoal.ExplicitEdition"/>). Inert unless
/// an upgrade provider is configured.
/// </summary>
internal sealed class ExplicitUpgradeSweep(
    MusicHoarderDbContext db,
    IEnumerable<IUpgradeProvider> upgradeProviders,
    IEnumerable<IDownloadProvider> downloadProviders,
    QualityUpgradeChannel channel,
    CleanEditSweep checks,
    IOwnerLookupService ownerLookup,
    IOptions<MusicEnricherOptions> options,
    IOptionsMonitor<SlskdOptions> slskdOptions,
    TimeProvider clock,
    ILogger<ExplicitUpgradeSweep> logger,
    IProviderRegistry? providerRegistry = null,
    IRuntimeSettingsService? runtimeSettings = null)
{
    /// <summary>
    /// How long a song waits after a provider was down. Longer than a quality upgrade's wait: the providers
    /// that did answer may each have sent a clean copy that had to be downloaded to be recognised.
    /// </summary>
    internal static readonly TimeSpan DeferredRetry = TimeSpan.FromDays(1);

    /// <summary>Queues the found songs that are due and returns how many were queued.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var automaticEnabled = runtimeSettings is not null
            ? (await runtimeSettings.GetAsync(ct)).AutomaticExplicitUpgradesEnabled
            : opts.EnableAutomaticExplicitUpgrades;
        if (!automaticEnabled)
            return 0;

        var eligibility = await ExplicitUpgradeEligibility.ResolveAsync(
            upgradeProviders, downloadProviders, opts, slskdOptions.CurrentValue, providerRegistry, logger, ct);
        if (!eligibility.HasAnyProvider)
            return 0;

        var ownerId = ownerLookup.OwnerUserId;
        StartCheckWhenDue(ownerId, opts);

        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now - TimeSpan.FromDays(Math.Max(0, opts.QualityUpgradeCooldownDays));
        var deferredCutoff = now - DeferredRetry;
        var found = await db.CleanEditChecks
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(c => c.OwnerUserId == ownerId
                && !c.KeptClean
                && (c.Verdict == CleanEditVerdict.CleanMaster || c.Verdict == CleanEditVerdict.MutedWords))
            .Where(c => c.Song.DeletedAtUtc == null && !c.Song.IsSynthetic && !c.Song.IsDuplicate
                && c.Song.LibraryBuildStatus == LibraryBuildStatus.Done
                && c.Song.DestinationPath != null
                && c.Song.Artist != null && c.Song.Artist != ""
                && c.Song.Title != null && c.Song.Title != "")
            .Where(c => !db.UpgradeRequests.IgnoreQueryFilters().Any(r => r.SongId == c.SongId
                && (r.Status == UpgradeRequestStatus.Queued
                    || r.Status == UpgradeRequestStatus.Searching
                    || r.Status == UpgradeRequestStatus.Downloading
                    || r.Status == UpgradeRequestStatus.AwaitingIngest
                    || (r.Goal == UpgradeGoal.ExplicitEdition
                        && r.UpdatedAtUtc >= (r.Status == UpgradeRequestStatus.Deferred ? deferredCutoff : cutoff)))))
            .OrderBy(c => c.SongId)
            .Select(c => new { c.SongId, c.FileStamp, c.KeptClean, c.Song.SourcePath, c.Song.Extension, DestinationPath = c.Song.DestinationPath! })
            .ToListAsync(ct);

        var requests = found
            // Shared provider, extension, managed-file, and keep-clean eligibility rules.
            .Where(c => eligibility.Evaluate(c.SourcePath, c.Extension, c.KeptClean) == ExplicitUpgradeEligibilityStatus.Eligible)
            // The verdict is about the file it was made for; a file replaced since is checked again first.
            .Where(c => CleanEditSweep.FileStamp(c.DestinationPath) == c.FileStamp)
            .Take(Math.Clamp(opts.QualityUpgradeBatchSize, 1, 500))
            .Select(c => new UpgradeRequest
            {
                SongId = c.SongId,
                OwnerUserId = ownerId,
                Trigger = UpgradeTrigger.Auto,
                Goal = UpgradeGoal.ExplicitEdition,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            })
            .ToList();
        if (requests.Count == 0)
            return 0;

        db.UpgradeRequests.AddRange(requests);
        await db.SaveChangesAsync(ct);
        foreach (var request in requests)
            channel.Enqueue(request.Id);

        logger.LogInformation("Queued {Count} clean edit(s) for their explicit version", requests.Count);
        return requests.Count;
    }

    /// <summary>
    /// Starts a check of the songs that have none for their current file. The first run after a restart
    /// starts at once; it skips every song already checked. A run the admin stopped stays stopped for
    /// one interval.
    /// </summary>
    private void StartCheckWhenDue(Guid ownerId, MusicEnricherOptions opts)
    {
        var last = checks.ProgressFor(ownerId);
        var interval = TimeSpan.FromHours(Math.Max(1, opts.CleanEditCheckIntervalHours));
        if (last.Running || last.CompletedAtUtc + interval > clock.GetUtcNow().UtcDateTime)
            return;
        checks.TryStart(ownerId);
    }
}
