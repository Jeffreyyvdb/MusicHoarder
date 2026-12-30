using System.IO.Abstractions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// One pass over the built album folders: fetches a cover for those that have none, then spends what is
/// left of the batch replacing Cover Art Archive covers with Spotify's.
/// <see cref="ExternalCoverArtSweepBackgroundService"/> decides when it runs, <see cref="CoverSweepFolder"/>
/// what each folder is searched by, and <see cref="CoverArtSweepRules"/> which folders are due.
/// </summary>
internal sealed class ExternalCoverArtSweep(
    MusicHoarderDbContext db,
    ICoverArtResolver coverArtResolver,
    IAlbumCoverWriter coverWriter,
    IFileSystem fileSystem,
    MusicEnricherOptions options,
    IProviderRegistry? providerRegistry)
{
    /// <summary>How a pass records its outcome: the cover it replaces, and its two kinds of miss.</summary>
    private sealed record Pass(string? OldValue, AlbumCoverFetchStatus Failed, AlbumCoverFetchStatus NotFound)
    {
        public static readonly Pass Fetch =
            new(null, AlbumCoverFetchStatus.Failed, AlbumCoverFetchStatus.NotFound);

        public static readonly Pass Upgrade =
            new(CoverArtSweepRules.CoverArtArchiveSource, AlbumCoverFetchStatus.UpgradeFailed, AlbumCoverFetchStatus.UpgradeNotFound);
    }

    /// <summary>Returns how many covers were written.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        // Built, real, non-demo tracks (background service bypasses the per-user filter). Unreleased
        // folders mix unrelated singles, so a single album cover would be wrong there. Demo rows must
        // never be swept: their destination is a read-only mount.
        // Materialize before grouping — the EF in-memory provider can't translate GroupBy here.
        var tracks = await db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .WhereBuiltForCoverSweep()
            .Select(s => new CoverSweepTrack(
                s.Id, s.OwnerUserId, s.SourcePath!, s.DestinationPath!, s.SourceReleasedAtUtc != null,
                s.Album, s.AlbumArtist, s.MusicBrainzReleaseId, s.MusicBrainzReleaseGroupId, s.SpotifyId,
                s.HasCoverArt))
            .ToListAsync(ct);

        var folders = CoverSweepFolder.FromTracks(tracks, fileSystem.Path.GetDirectoryName);
        if (folders.Count == 0)
            return 0;

        var covered = folders.Where(f => f.IsFlaggedCovered).ToList();
        var unflagged = folders.Where(f => !f.IsFlaggedCovered).ToList();
        var runId = Guid.NewGuid();
        var written = 0;
        var attempted = 0;

        if (unflagged.Count > 0)
        {
            var cooldowns = await LoadCooldownsAsync(unflagged, ct);
            var (missing, onDisk) = ProbeDueFolders(unflagged, cooldowns, now, ct);
            await FlagSongsAsync(onDisk, ct);
            covered.AddRange(onDisk);

            attempted = missing.Count;
            written += await FetchMissingAsync(missing, cooldowns, runId, ct);
        }

        var spotifyUpgradesEnabled = await CoverArtSweepRules.SpotifyReplacesArchiveCoversAsync(providerRegistry, options, ct);
        var remainingBudget = options.ExternalCoverArtSweepBatchSize - attempted;
        if (spotifyUpgradesEnabled && remainingBudget > 0 && covered.Count > 0)
            written += await UpgradeArchiveCoversAsync(covered, remainingBudget, now, runId, ct);

        return written;
    }

    /// <summary>
    /// Filters by cooldown first, then probes disk lazily until the batch budget of genuinely missing
    /// folders is filled. A folder found to already have a cover on disk is outside the budget.
    /// </summary>
    private (List<CoverSweepFolder> Missing, List<CoverSweepFolder> OnDisk) ProbeDueFolders(
        List<CoverSweepFolder> unflagged,
        Dictionary<string, AlbumCoverFetchAttempt> cooldowns,
        DateTime now,
        CancellationToken ct)
    {
        var missing = new List<CoverSweepFolder>();
        var onDisk = new List<CoverSweepFolder>();
        foreach (var candidate in unflagged)
        {
            if (missing.Count >= options.ExternalCoverArtSweepBatchSize)
                break;

            if (!CoverArtSweepRules.IsMissingFolderDue(cooldowns.GetValueOrDefault(candidate.Path), now))
                continue;

            ct.ThrowIfCancellationRequested();
            switch (coverArtResolver.ProbeDirectoryCover(candidate.Path))
            {
                case FolderCoverState.HasCover:
                    onDisk.Add(candidate);
                    break;
                case FolderCoverState.MissingCover:
                    missing.Add(candidate);
                    break;
                case FolderCoverState.NotFound:
                    break;
            }
        }

        return (missing, onDisk);
    }

    /// <summary>Heals the flag of every track in folders whose cover is already on disk, in one save.</summary>
    private async Task FlagSongsAsync(List<CoverSweepFolder> onDisk, CancellationToken ct)
    {
        var healedSongIds = onDisk.SelectMany(f => f.SongIds).ToList();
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
    }

    private async Task<int> FetchMissingAsync(
        List<CoverSweepFolder> missing,
        Dictionary<string, AlbumCoverFetchAttempt> cooldowns,
        Guid runId,
        CancellationToken ct)
    {
        var written = 0;
        foreach (var folder in missing)
        {
            ct.ThrowIfCancellationRequested();

            var result = await coverWriter.WriteIfMissingAsync(
                folder.Path, folder.EmbeddedArtPath, folder.Query, destinationVerified: true, ct);

            // Flag the freshly written cover so it surfaces immediately on the grid/hero.
            if (result.Written)
                await DestinationCoverFlagger.FlagFolderAsync(db, folder.Path, fileSystem.Path.DirectorySeparatorChar, ct);

            if (await PersistOutcomeAsync(Pass.Fetch, folder, cooldowns, runId, result, ct))
                written++;
        }

        return written;
    }

    private async Task<int> UpgradeArchiveCoversAsync(
        List<CoverSweepFolder> covered, int budget, DateTime now, Guid runId, CancellationToken ct)
    {
        var coverEvents = await db.LibraryWriteEvents
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => e.Kind == LibraryWriteEventKind.AlbumCoverWritten
                && e.AlbumFolder != null)
            .Select(e => new CoverWriteRecord(e.Id, e.AlbumFolder!, e.WrittenAtUtc, e.NewValue))
            .ToListAsync(ct);

        var caaFolders = CoverArtSweepRules.CoverArtArchiveFolders(coverEvents);
        var candidates = covered.Where(f => caaFolders.Contains(f.Path)).ToList();
        if (candidates.Count == 0)
            return 0;

        var cooldowns = await LoadCooldownsAsync(candidates, ct);
        var due = new List<CoverSweepFolder>();
        foreach (var candidate in candidates)
        {
            if (due.Count >= budget)
                break;

            if (!CoverArtSweepRules.IsUpgradeDue(cooldowns.GetValueOrDefault(candidate.Path), now))
                continue;

            ct.ThrowIfCancellationRequested();
            if (coverArtResolver.ProbeDirectoryCover(candidate.Path) == FolderCoverState.HasCover)
            {
                due.Add(candidate);
            }
        }

        var written = 0;
        foreach (var folder in due)
        {
            ct.ThrowIfCancellationRequested();

            var result = await coverWriter.ReplaceWithSpotifyAsync(
                folder.Path, folder.Query, destinationVerified: true, ct);
            if (result.Skipped)
            {
                // Spotify covers disabled or credentials not configured — leave remaining
                // Cover Art Archive folders untouched with no cooldowns recorded.
                break;
            }

            if (result.Written)
                await DestinationCoverFlagger.FlagFolderAsync(db, folder.Path, fileSystem.Path.DirectorySeparatorChar, ct);

            if (await PersistOutcomeAsync(Pass.Upgrade, folder, cooldowns, runId, result, ct))
                written++;
        }

        return written;
    }

    private Task<Dictionary<string, AlbumCoverFetchAttempt>> LoadCooldownsAsync(
        List<CoverSweepFolder> folders, CancellationToken ct)
    {
        var keys = folders.Select(f => f.Path).ToList();
        return db.AlbumCoverFetchAttempts
            .Where(a => keys.Contains(a.AlbumFolder))
            .ToDictionaryAsync(a => a.AlbumFolder, StringComparer.Ordinal, ct);
    }

    private async Task<bool> PersistOutcomeAsync(
        Pass pass,
        CoverSweepFolder folder,
        Dictionary<string, AlbumCoverFetchAttempt> cooldowns,
        Guid runId,
        AlbumCoverWriteResult result,
        CancellationToken ct)
    {
        if (result.Written)
        {
            if (cooldowns.TryGetValue(folder.Path, out var resolved))
            {
                db.AlbumCoverFetchAttempts.Remove(resolved);
            }

            var rep = folder.Representative;
            db.LibraryWriteEvents.Add(new LibraryWriteEvent
            {
                OwnerUserId = rep.OwnerUserId,
                RunId = runId,
                SongId = rep.Id,
                Kind = LibraryWriteEventKind.AlbumCoverWritten,
                WrittenAtUtc = DateTime.UtcNow,
                AlbumFolder = folder.Path,
                AlbumArtist = rep.AlbumArtist,
                Album = rep.Album,
                FieldName = "Cover",
                OldValue = pass.OldValue,
                NewValue = result.Source == "source" ? "written" : $"fetched:{result.Source}",
            });
        }
        else if (!result.Skipped)
        {
            RecordCooldown(
                cooldowns, folder.Path,
                result.TransientFailure ? pass.Failed : pass.NotFound,
                result.TransientFailure);
        }

        // Persist per folder so a cancelled sweep keeps the cooldowns/events it already earned.
        await db.SaveChangesAsync(ct);
        return result.Written;
    }

    private void RecordCooldown(
        Dictionary<string, AlbumCoverFetchAttempt> cooldowns,
        string folder,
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
            ? DateTime.UtcNow.AddHours(options.ExternalCoverArtFailedRetryHours)
            : options.ExternalCoverArtNotFoundRetryDays > 0
                ? DateTime.UtcNow.AddDays(options.ExternalCoverArtNotFoundRetryDays)
                : null;
    }
}
