using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// Periodic sweep that fetches external cover art for already-built album folders still missing a
/// cover on disk — the back-catalog counterpart of the library builder's post-batch cover pass (which
/// only sees freshly built tracks) — and upgrades existing Cover Art Archive covers to Spotify when
/// Spotify covers are enabled and configured. Per-folder retry cooldowns are persisted in
/// <see cref="AlbumCoverFetchAttempt"/> so transient provider failures retry sooner than clean
/// "no provider has it" misses, and restarts don't re-hammer the providers. Folders are processed
/// sequentially: the per-provider rate limiters dominate throughput, and iTunes' backoff window is
/// shared with the enrichment provider, so parallelism would only trip throttles.
/// </summary>
public sealed class ExternalCoverArtSweepBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<MusicEnricherOptions> options,
    ILogger<ExternalCoverArtSweepBackgroundService> logger,
    BackgroundWorkStatus? status = null,
    IProviderRegistry? providerRegistry = null) : BackgroundService
{
    // Let startup work (migrations, demo seeding) settle first.
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (providerRegistry is null && !opts.EnableExternalCoverArtFetch)
        {
            logger.LogInformation("External cover art sweep disabled (EnableExternalCoverArtFetch=false)");
            return;
        }

        logger.LogInformation(
            "External cover art sweep started. Interval={IntervalMinutes}m, BatchSize={BatchSize}",
            opts.ExternalCoverArtSweepIntervalMinutes, opts.ExternalCoverArtSweepBatchSize);

        status?.Idle(BackgroundJobIds.CoverArt, DateTime.UtcNow + InitialDelay);
        if (providerRegistry is not null)
        {
            if (!await providerRegistry.WaitForChangeOrDelayAsync(ProviderCategory.AlbumCover, InitialDelay, stoppingToken))
                return;
        }
        else
        {
            try
            {
                await Task.Delay(InitialDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var observedChange = providerRegistry?.ObserveChanges(ProviderCategory.AlbumCover);
            var interval = TimeSpan.FromMinutes(options.Value.ExternalCoverArtSweepIntervalMinutes);
            try
            {
                if (providerRegistry is not null
                    && !await providerRegistry.HasAnyEnabledAsync(ProviderCategory.AlbumCover, stoppingToken))
                {
                    status?.Idle(BackgroundJobIds.CoverArt, DateTime.UtcNow + interval);
                    if (!await providerRegistry.WaitForChangeOrDelayAsync(ProviderCategory.AlbumCover, interval, stoppingToken, observedChange))
                        break;
                    continue;
                }

                status?.Working(BackgroundJobIds.CoverArt);
                var written = await RunSweepAsync(stoppingToken);
                if (written > 0)
                {
                    logger.LogInformation("External cover art sweep wrote {Count} covers", written);
                }
                status?.Idle(BackgroundJobIds.CoverArt, DateTime.UtcNow + interval, worked: written > 0);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "External cover art sweep failed");
                status?.Failing(BackgroundJobIds.CoverArt, ex, DateTime.UtcNow + interval);
            }

            if (providerRegistry is not null)
            {
                if (!await providerRegistry.WaitForChangeOrDelayAsync(ProviderCategory.AlbumCover, interval, stoppingToken, observedChange))
                    break;
            }
            else
            {
                try
                {
                    await Task.Delay(interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    internal async Task<int> RunSweepAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var now = DateTime.UtcNow;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var coverArtResolver = scope.ServiceProvider.GetRequiredService<ICoverArtResolver>();
        var coverWriter = scope.ServiceProvider.GetRequiredService<IAlbumCoverWriter>();
        var fileSystem = scope.ServiceProvider.GetRequiredService<System.IO.Abstractions.IFileSystem>();

        // Built, real, non-demo tracks (background service bypasses the per-user filter). Unreleased
        // folders mix unrelated singles, so a single album cover would be wrong there. Demo rows must
        // never be swept: their destination is a read-only mount.
        // Materialize before grouping — the EF in-memory provider can't translate GroupBy here.
        var rows = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereBuiltForCoverSweep()
            .Select(s => new SweepRow(
                s.Id, s.OwnerUserId, s.SourcePath!, s.DestinationPath!, s.SourceReleasedAtUtc != null,
                s.Album, s.AlbumArtist, s.MusicBrainzReleaseId, s.MusicBrainzReleaseGroupId, s.SpotifyId,
                s.HasCoverArt))
            .ToListAsync(ct);

        if (rows.Count == 0)
            return 0;

        // One candidate per destination album folder without touching disk. Folder-level HasCoverArt
        // matches CoverArtInsight.LoadLibraryAsync: a folder is considered covered if any built track
        // in it is flagged. Prefer a track carrying a Spotify id (primary official-art key), then one
        // with a release MBID (Cover Art Archive fallback), then lowest id. Merge identifiers across
        // all tracks in the folder so Spotify and MBID lookups both get a key even when different
        // tracks carry them.
        var flaggedFolders = new Dictionary<string, FolderCandidate>(StringComparer.Ordinal);
        var unflaggedFolders = new List<FolderCandidate>();
        foreach (var group in rows.GroupBy(r => fileSystem.Path.GetDirectoryName(r.DestinationPath) ?? string.Empty, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(group.Key))
                continue;

            var rep = group
                .OrderByDescending(r => !string.IsNullOrWhiteSpace(r.SpotifyId))
                .ThenByDescending(r => !string.IsNullOrWhiteSpace(r.MusicBrainzReleaseId))
                .ThenBy(r => r.Id)
                .First();
            var spotifyId = group.Select(r => r.SpotifyId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            var mbReleaseId = group.Select(r => r.MusicBrainzReleaseId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            var mbReleaseGroupId = group.Select(r => r.MusicBrainzReleaseGroupId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            var songIds = group.Select(r => r.Id).ToList();
            var candidate = new FolderCandidate(
                group.Key,
                rep,
                new ExternalCoverArtQuery(mbReleaseId, mbReleaseGroupId, rep.AlbumArtist, rep.Album, spotifyId),
                songIds);

            if (group.Any(r => r.HasCoverArt))
                flaggedFolders[group.Key] = candidate;
            else
                unflaggedFolders.Add(candidate);
        }

        if (flaggedFolders.Count == 0 && unflaggedFolders.Count == 0)
            return 0;

        var runId = Guid.NewGuid();
        var written = 0;
        var attempted = 0;

        // Pass 1: unflagged folders. Filter by cooldown in PostgreSQL first, then probe disk lazily
        // until the batch budget of genuinely missing folders is filled. Any unflagged folder found
        // to already have a cover on disk is healed in one batched DB save and excluded from the budget.
        if (unflaggedFolders.Count > 0)
        {
            var unflaggedKeys = unflaggedFolders.Select(f => f.Folder).ToList();
            var cooldowns = await db.AlbumCoverFetchAttempts
                .Where(a => unflaggedKeys.Contains(a.AlbumFolder))
                .ToDictionaryAsync(a => a.AlbumFolder, StringComparer.Ordinal, ct);

            var dueMissing = new List<FolderCandidate>();
            var healedSongIds = new List<int>();
            foreach (var candidate in unflaggedFolders)
            {
                if (dueMissing.Count >= opts.ExternalCoverArtSweepBatchSize)
                    break;

                if (!CoverArtSweepRules.IsMissingFolderDue(cooldowns.GetValueOrDefault(candidate.Folder), now))
                    continue;

                ct.ThrowIfCancellationRequested();
                switch (coverArtResolver.ProbeDirectoryCover(candidate.Folder))
                {
                    case FolderCoverState.HasCover:
                        healedSongIds.AddRange(candidate.SongIds);
                        flaggedFolders[candidate.Folder] = candidate;
                        break;
                    case FolderCoverState.MissingCover:
                        dueMissing.Add(candidate);
                        break;
                    case FolderCoverState.NotFound:
                        break;
                }
            }

            if (healedSongIds.Count > 0)
            {
                var songsToHeal = await db.Songs
                    .IgnoreQueryFilters()
                    .Where(s => healedSongIds.Contains(s.Id) && !s.HasCoverArt)
                    .ToListAsync(ct);

                foreach (var song in songsToHeal)
                {
                    song.HasCoverArt = true;
                }

                if (songsToHeal.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                }
            }

            foreach (var item in dueMissing)
            {
                ct.ThrowIfCancellationRequested();
                attempted++;

                var (folder, rep, query, _) = item;
                // A released row has no staged source left; its destination copy still carries the
                // embedded art the tag writer copied across, so read from there instead.
                var audioPath = rep.SourceReleased ? rep.DestinationPath : rep.SourcePath;
                var result = await coverWriter.WriteIfMissingAsync(
                    folder, audioPath, query, destinationVerified: true, ct);

                if (result.Written)
                {
                    written++;

                    // Flag the freshly written cover so it surfaces immediately on the grid/hero.
                    await DestinationCoverFlagger.FlagFolderAsync(db, folder, fileSystem.Path.DirectorySeparatorChar, ct);

                    if (cooldowns.TryGetValue(folder, out var resolved))
                    {
                        db.AlbumCoverFetchAttempts.Remove(resolved);
                    }

                    db.LibraryWriteEvents.Add(new LibraryWriteEvent
                    {
                        OwnerUserId = rep.OwnerUserId,
                        RunId = runId,
                        SongId = rep.Id,
                        Kind = LibraryWriteEventKind.AlbumCoverWritten,
                        WrittenAtUtc = DateTime.UtcNow,
                        AlbumFolder = folder,
                        AlbumArtist = rep.AlbumArtist,
                        Album = rep.Album,
                        FieldName = "Cover",
                        NewValue = result.Source == "source" ? "written" : $"fetched:{result.Source}",
                    });
                }
                else if (!result.Skipped)
                {
                    RecordCooldown(
                        db, cooldowns, folder, opts,
                        result.TransientFailure ? AlbumCoverFetchStatus.Failed : AlbumCoverFetchStatus.NotFound,
                        result.TransientFailure);
                }

                // Persist per folder so a cancelled sweep keeps the cooldowns/events it already earned.
                await db.SaveChangesAsync(ct);
            }
        }

        // Pass 2: upgrade existing Cover Art Archive covers to Spotify when Spotify is enabled and outranks CAA.
        var spotifyUpgradesEnabled = providerRegistry is not null
            ? await providerRegistry.IsEnabledAsync(ProviderModuleIds.CoverSpotify, ct)
                && (!await providerRegistry.IsEnabledAsync(ProviderModuleIds.CoverArtArchive, ct)
                    || await providerRegistry.GetPriorityAsync(ProviderModuleIds.CoverSpotify, ct)
                        < await providerRegistry.GetPriorityAsync(ProviderModuleIds.CoverArtArchive, ct))
            : opts.EnableSpotifyCovers;
        var remainingBudget = opts.ExternalCoverArtSweepBatchSize - attempted;
        if (spotifyUpgradesEnabled && remainingBudget > 0 && flaggedFolders.Count > 0)
        {
            var coverEvents = await db.LibraryWriteEvents
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten
                    && e.AlbumFolder != null)
                .Select(e => new CoverWriteRecord(e.Id, e.AlbumFolder!, e.WrittenAtUtc, e.NewValue))
                .ToListAsync(ct);

            var caaFolders = CoverArtSweepRules.CoverArtArchiveFolders(coverEvents);

            if (caaFolders.Count > 0)
            {
                var upgradeCandidates = flaggedFolders.Values
                    .Where(f => caaFolders.Contains(f.Folder))
                    .ToList();

                if (upgradeCandidates.Count > 0)
                {
                    var upgradeKeys = upgradeCandidates.Select(f => f.Folder).ToList();
                    var upgradeCooldowns = await db.AlbumCoverFetchAttempts
                        .Where(a => upgradeKeys.Contains(a.AlbumFolder))
                        .ToDictionaryAsync(a => a.AlbumFolder, StringComparer.Ordinal, ct);

                    var upgradeDue = new List<FolderCandidate>();
                    foreach (var candidate in upgradeCandidates)
                    {
                        if (upgradeDue.Count >= remainingBudget)
                            break;

                        if (!CoverArtSweepRules.IsUpgradeDue(upgradeCooldowns.GetValueOrDefault(candidate.Folder), now))
                            continue;

                        ct.ThrowIfCancellationRequested();
                        if (coverArtResolver.ProbeDirectoryCover(candidate.Folder) == FolderCoverState.HasCover)
                        {
                            upgradeDue.Add(candidate);
                        }
                    }

                    foreach (var (folder, rep, query, _) in upgradeDue)
                    {
                        ct.ThrowIfCancellationRequested();

                        var result = await coverWriter.ReplaceWithSpotifyAsync(
                            folder, query, destinationVerified: true, ct);
                        if (result.Skipped)
                        {
                            // Spotify covers disabled or credentials not configured — leave remaining
                            // Cover Art Archive folders untouched with no cooldowns recorded.
                            break;
                        }

                        if (result.Written)
                        {
                            written++;

                            await DestinationCoverFlagger.FlagFolderAsync(db, folder, fileSystem.Path.DirectorySeparatorChar, ct);

                            if (upgradeCooldowns.TryGetValue(folder, out var resolved))
                            {
                                db.AlbumCoverFetchAttempts.Remove(resolved);
                            }

                            db.LibraryWriteEvents.Add(new LibraryWriteEvent
                            {
                                OwnerUserId = rep.OwnerUserId,
                                RunId = runId,
                                SongId = rep.Id,
                                Kind = LibraryWriteEventKind.AlbumCoverWritten,
                                WrittenAtUtc = DateTime.UtcNow,
                                AlbumFolder = folder,
                                AlbumArtist = rep.AlbumArtist,
                                Album = rep.Album,
                                FieldName = "Cover",
                                OldValue = CoverArtSweepRules.CoverArtArchiveSource,
                                NewValue = $"fetched:{result.Source}",
                            });
                        }
                        else
                        {
                            RecordCooldown(
                                db, upgradeCooldowns, folder, opts,
                                result.TransientFailure ? AlbumCoverFetchStatus.UpgradeFailed : AlbumCoverFetchStatus.UpgradeNotFound,
                                result.TransientFailure);
                        }

                        await db.SaveChangesAsync(ct);
                    }
                }
            }
        }

        return written;
    }

    private static void RecordCooldown(
        MusicHoarderDbContext db,
        Dictionary<string, AlbumCoverFetchAttempt> cooldowns,
        string folder,
        MusicEnricherOptions opts,
        AlbumCoverFetchStatus status,
        bool transientFailure)
    {
        if (!cooldowns.TryGetValue(folder, out var attempt))
        {
            attempt = new AlbumCoverFetchAttempt { AlbumFolder = folder };
            cooldowns[folder] = attempt;
            db.AlbumCoverFetchAttempts.Add(attempt);
        }

        attempt.AttemptCount++;
        attempt.LastAttemptAtUtc = DateTime.UtcNow;
        attempt.Status = status;
        attempt.NextRetryAfterUtc = transientFailure
            ? DateTime.UtcNow.AddHours(opts.ExternalCoverArtFailedRetryHours)
            : opts.ExternalCoverArtNotFoundRetryDays > 0
                ? DateTime.UtcNow.AddDays(opts.ExternalCoverArtNotFoundRetryDays)
                : null;
    }

    private sealed record FolderCandidate(
        string Folder, SweepRow Representative, ExternalCoverArtQuery Query, List<int> SongIds);

    private sealed record SweepRow(
        int Id, Guid OwnerUserId, string SourcePath, string DestinationPath, bool SourceReleased,
        string? Album, string? AlbumArtist, string? MusicBrainzReleaseId, string? MusicBrainzReleaseGroupId,
        string? SpotifyId, bool HasCoverArt);
}
