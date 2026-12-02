using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Download;

/// <summary>
/// One pass of the automatic quality-upgrade sweep: find lossy tracks already built into the library
/// and queue them for an upgrade to lossless, reusing the exact same request → worker → merge pipeline
/// as the manual "find better quality" button. Opt-out via
/// <see cref="MusicEnricherOptions.EnableAutomaticQualityUpgrades"/> and inert unless a lossless-capable
/// provider (slskd / spotiflac) is configured. Bounded per pass and rate-limited per song so it never
/// hammers external services or re-chases a track that has no better source.
/// </summary>
public class AutomaticUpgradeSweep(
    MusicHoarderDbContext db,
    IEnumerable<IUpgradeProvider> upgradeProviders,
    IEnumerable<IDownloadProvider> downloadProviders,
    QualityUpgradeChannel channel,
    IOwnerLookupService ownerLookup,
    IOptions<MusicEnricherOptions> options,
    ILogger<AutomaticUpgradeSweep> logger,
    IProviderRegistry? providerRegistry = null)
{
    /// <summary>Queues eligible songs and returns how many were queued this pass (0 = disabled, no
    /// provider, or nothing eligible).</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var opts = options.Value;
        if (!opts.EnableAutomaticQualityUpgrades)
            return 0;

        // Is any configured provider able to upgrade a lossy file? Probe with a lossy floor — the only
        // scope we target — so an all-lossy library on an instance with no slskd/spotiflac is a no-op.
        var lossyProbe = new UpgradeFloor(AudioCodecTier.Lossy, AudioQuality.Score(".mp3", 0), null);
        var orderedUpgraders = providerRegistry is not null
            ? await providerRegistry.GetEnabledAsync(
                ProviderCategory.QualityUpgrade, upgradeProviders, p => ProviderModuleIds.ForUpgradeProvider(p.Name), ct)
            : DownloadProviderChain.Resolve(
                DownloadProviderChain.Names(opts),
                upgradeProviders,
                p => p.Name,
                logger,
                ignoreNames: downloadProviders.Select(p => p.Name));
        var activeProviders = orderedUpgraders
            .Where(p => p.CanUpgrade(lossyProbe))
            .ToList();
        if (activeProviders.Count == 0)
            return 0;

        var ownerId = ownerLookup.OwnerUserId;
        var cooldown = TimeSpan.FromDays(Math.Max(0, opts.QualityUpgradeCooldownDays));
        var cutoff = DateTime.UtcNow - cooldown;
        var deferredCutoff = DateTime.UtcNow - TimeSpan.FromHours(Math.Max(1, opts.QualityUpgradeDeferredRetryHours));
        var batchSize = Math.Clamp(opts.QualityUpgradeBatchSize, 1, 500);
        var lossyExtensions = AudioQuality.LossyExtensions;

        // Songs to skip: one with an in-flight request, or one whose most recent attempt (of any kind)
        // is still inside the cooldown window — don't re-chase a track that just came up empty. A
        // Deferred request (the provider was unreachable, nothing was searched) only blocks for the
        // much shorter deferred window.
        var blockedSongIds = await db.UpgradeRequests
            .IgnoreQueryFilters()
            .Where(r => r.OwnerUserId == ownerId
                && (r.Status == UpgradeRequestStatus.Queued
                    || r.Status == UpgradeRequestStatus.Searching
                    || r.Status == UpgradeRequestStatus.Downloading
                    || r.Status == UpgradeRequestStatus.AwaitingIngest
                    || (r.Status == UpgradeRequestStatus.Deferred && r.UpdatedAtUtc >= deferredCutoff)
                    || (r.Status != UpgradeRequestStatus.Deferred && r.UpdatedAtUtc >= cutoff)))
            .Select(r => r.SongId)
            .Distinct()
            .ToListAsync(ct);

        // Songs that were delivered by a fallback provider because the preferred one was down get the
        // first slots: they are the ones a now-recovered provider is most likely to improve.
        var prioritySongIds = await db.WishlistItems
            .IgnoreQueryFilters()
            .Where(w => w.OwnerUserId == ownerId
                && w.FallbackFromProvider != null
                && w.DownloadedSongId != null)
            .Select(w => w.DownloadedSongId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var query = db.Songs
            .IgnoreQueryFilters()
            .Where(s => s.OwnerUserId == ownerId)
            .ExcludingDemoTenant()
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic && !s.IsDuplicate
                && s.LibraryBuildStatus == LibraryBuildStatus.Done
                && s.Artist != null && s.Artist != ""
                && s.Title != null && s.Title != ""
                && s.Extension != null && lossyExtensions.Contains(s.Extension.ToLower())
                && !blockedSongIds.Contains(s.Id));

        // When every active upgrade provider needs a streaming catalog identity (e.g. spotiflac alone,
        // without slskd), skip unreleased tracks and tracks lacking a non-blank SpotifyId or ISRC —
        // otherwise they immediately fail with "no resolvable Spotify id" (or risk matching the wrong
        // track on a stale SpotifyId) and burn batch slots that released tracks could use.
        if (activeProviders.All(p => p.RequiresStreamingIdentity))
            query = query.Where(UpgradeEligibility.HasStreamingIdentityExpression);

        var candidateIds = await query
            .OrderByDescending(s => prioritySongIds.Contains(s.Id))
            .ThenBy(s => s.Id)
            .Select(s => s.Id)
            .Take(batchSize)
            .ToListAsync(ct);

        if (candidateIds.Count == 0)
            return 0;

        var now = DateTime.UtcNow;
        var requests = candidateIds.Select(id => new UpgradeRequest
        {
            SongId = id,
            OwnerUserId = ownerId,
            Trigger = UpgradeTrigger.Auto,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        }).ToList();

        db.UpgradeRequests.AddRange(requests);
        await db.SaveChangesAsync(ct);

        foreach (var request in requests)
            channel.Enqueue(request.Id);

        logger.LogInformation("Auto-upgrade sweep queued {Count} lossy track(s) for quality upgrade", requests.Count);
        return requests.Count;
    }
}
