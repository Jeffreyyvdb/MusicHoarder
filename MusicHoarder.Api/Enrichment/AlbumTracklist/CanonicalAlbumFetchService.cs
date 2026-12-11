using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Enrichment.AlbumTracklist;

/// <summary>
/// Background sweep that builds a reconciled canonical tracklist for each album once it lands in the
/// library (≥1 <see cref="EnrichmentStatus.Matched"/> song). For each album identity it runs every
/// enabled <see cref="IAlbumTracklistProvider"/> concurrently, keeps the candidates that are this album
/// (<see cref="CanonicalAlbumMatch"/>), reconciles them via <see cref="AlbumTracklistReconciler"/>, and
/// persists a <see cref="CanonicalAlbum"/> + its tracks so the album view can show every real track and
/// grey out the ones the user is missing.
/// </summary>
public sealed class CanonicalAlbumFetchService(
    IServiceScopeFactory scopeFactory,
    IEnumerable<IAlbumTracklistProvider> providers,
    IOptions<MusicEnricherOptions> options,
    ILogger<CanonicalAlbumFetchService> logger,
    IProviderRegistry? providerRegistry = null) : BackgroundService
{
    private readonly IReadOnlyList<IAlbumTracklistProvider> _providers = providers.ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (providerRegistry is null && !opts.EnableCanonicalAlbumFetch)
        {
            logger.LogInformation("Canonical-album fetch service disabled (EnableCanonicalAlbumFetch=false)");
            return;
        }

        logger.LogInformation(
            "Canonical-album fetch service started. BatchSize={BatchSize}, IdleDelay={IdleDelay}s",
            opts.CanonicalAlbumFetchBatchSize, opts.CanonicalAlbumFetchIdleDelaySeconds);

        var baseIdle = Math.Max(1, opts.CanonicalAlbumFetchIdleDelaySeconds);
        var maxIdle = Math.Max(baseIdle, opts.CanonicalAlbumFetchMaxIdleDelaySeconds);
        var currentIdle = baseIdle;

        while (!stoppingToken.IsCancellationRequested)
        {
            var observedChange = providerRegistry?.ObserveChanges(ProviderCategory.AlbumTracklist);
            int fetched;
            try
            {
                if (providerRegistry is not null
                    && !await providerRegistry.HasAnyEnabledAsync(ProviderCategory.AlbumTracklist, stoppingToken))
                {
                    if (!await providerRegistry.WaitForChangeOrDelayAsync(
                            ProviderCategory.AlbumTracklist, TimeSpan.FromSeconds(maxIdle), stoppingToken, observedChange))
                        break;
                    currentIdle = baseIdle;
                    continue;
                }

                fetched = await RunSweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Canonical-album fetch sweep failed");
                fetched = 0;
            }

            if (fetched > 0)
            {
                // Active: reset the backoff and process the next batch promptly.
                currentIdle = baseIdle;
                continue;
            }

            var waited = providerRegistry is not null
                ? await providerRegistry.WaitForChangeOrDelayAsync(
                    ProviderCategory.AlbumTracklist, TimeSpan.FromSeconds(currentIdle), stoppingToken, observedChange)
                : await DelayIdleAsync(currentIdle, stoppingToken);
            if (!waited)
                break;

            // Nothing to do — back off (doubling, capped) so an idle library doesn't re-scan every 30s.
            currentIdle = Math.Min(maxIdle, currentIdle * 2);
        }
    }

    internal async Task<int> RunSweepAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var now = DateTime.UtcNow;
        var batchSize = opts.CanonicalAlbumFetchBatchSize;
        var currentSignature = CanonicalAlbumMatch.ComputeValidationSignature(
            opts.IdentityTitleThreshold, opts.IdentityArtistThreshold);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var enabledProviders = providerRegistry is not null
            ? await providerRegistry.GetEnabledAsync(ProviderCategory.AlbumTracklist, _providers, p => p.ModuleId, ct)
            : _providers.Where(p => p.IsEnabled(opts)).ToList();

        var sourcesChangedAt = enabledProviders.Count == 0 || providerRegistry is null
            ? null
            : await providerRegistry.GetLatestChangeAsync(enabledProviders.Select(p => p.ModuleId), ct);

        // The library owner's matched songs that name an album+artist (background service bypasses the
        // per-user filter). Only theirs: a fetched album feeds AlbumGradingBackgroundService, which grades
        // on their key, and album completion, which fills their library.
        var ownerSongs = OwnerMatchedAlbumSongs(db);

        // 1. Up to batchSize distinct (NormalizedArtistKey, NormalizedAlbumKey) pairs with no CanonicalAlbum row.
        var missingKeys = enabledProviders.Count > 0
            ? await ownerSongs
                .Where(s => !db.CanonicalAlbums.Any(a =>
                    a.ArtistKey == s.NormalizedArtistKey && a.AlbumKey == s.NormalizedAlbumKey))
                .Select(s => new { ArtistKey = s.NormalizedArtistKey!, AlbumKey = s.NormalizedAlbumKey! })
                .Distinct()
                .OrderBy(k => k.ArtistKey)
                .ThenBy(k => k.AlbumKey)
                .Take(batchSize)
                .ToListAsync(ct)
            : [];

        // 2. Remaining batch capacity of existing CanonicalAlbum rows matching NeedsFetch that still have
        //    at least one matched owner song.
        var retryBudget = batchSize - missingKeys.Count;
        var retryCandidates = enabledProviders.Count > 0 && retryBudget > 0
            ? await (sourcesChangedAt is { } changedAt
                ? db.CanonicalAlbums.AsNoTracking()
                    .Where(a => a.Status != CanonicalAlbumStatus.Fetched
                        && (a.Status == CanonicalAlbumStatus.Pending
                            || a.NextRetryAfterUtc == null
                            || a.NextRetryAfterUtc <= now
                            || a.FetchedAtUtc < changedAt))
                : db.CanonicalAlbums.AsNoTracking()
                    .Where(a => a.Status != CanonicalAlbumStatus.Fetched
                        && (a.Status == CanonicalAlbumStatus.Pending
                            || a.NextRetryAfterUtc == null
                            || a.NextRetryAfterUtc <= now)))
                .Where(a => ownerSongs.Any(s =>
                    s.NormalizedArtistKey == a.ArtistKey && s.NormalizedAlbumKey == a.AlbumKey))
                .OrderBy(a => a.Id)
                .Select(a => new { a.Id, a.ArtistKey, a.AlbumKey })
                .Take(retryBudget)
                .ToListAsync(ct)
            : [];

        // 3. Up to batchSize Fetched rows whose ValidationSignature is null or outdated and that still
        //    have at least one matched owner song.
        var unvalidated = await db.CanonicalAlbums
            .AsNoTracking()
            .Where(a => a.Status == CanonicalAlbumStatus.Fetched
                && (a.ValidationSignature == null || a.ValidationSignature != currentSignature)
                && ownerSongs.Any(s =>
                    s.NormalizedArtistKey == a.ArtistKey && s.NormalizedAlbumKey == a.AlbumKey))
            .OrderBy(a => a.Id)
            .Select(a => new UnvalidatedAlbum(a.Id, a.ArtistKey, a.AlbumKey, a.DisplayTitle, a.DisplayArtist))
            .Take(batchSize)
            .ToListAsync(ct);

        if (missingKeys.Count == 0 && retryCandidates.Count == 0 && unvalidated.Count == 0)
            return 0;

        if (unvalidated.Count > 0)
            await RetireMismatchedAsync(db, unvalidated, currentSignature, now, ct);

        if (enabledProviders.Count == 0 || (missingKeys.Count == 0 && retryCandidates.Count == 0))
            return 0;

        var toFetchKeys = new List<(string ArtistKey, string AlbumKey)>(missingKeys.Count + retryCandidates.Count);
        foreach (var k in missingKeys)
            toFetchKeys.Add((k.ArtistKey, k.AlbumKey));
        foreach (var r in retryCandidates)
            toFetchKeys.Add((r.ArtistKey, r.AlbumKey));

        var songsByKey = await LoadSongHintsByKeyAsync(db, toFetchKeys, ct);

        Dictionary<(string ArtistKey, string AlbumKey), CanonicalAlbum> existingByKey;
        if (retryCandidates.Count > 0)
        {
            var retryIds = retryCandidates.Select(r => r.Id).ToList();
            var existing = await db.CanonicalAlbums
                .Include(a => a.Tracks)
                .Where(a => retryIds.Contains(a.Id))
                .ToListAsync(ct);
            existingByKey = existing.ToDictionary(a => (a.ArtistKey, a.AlbumKey));
        }
        else
        {
            existingByKey = [];
        }

        logger.LogInformation("Canonical-album sweep: {Count} album(s) to reconcile", toFetchKeys.Count);
        var fetched = 0;

        foreach (var key in toFetchKeys)
        {
            ct.ThrowIfCancellationRequested();

            if (!songsByKey.TryGetValue(key, out var members) || members.Count == 0)
                continue;

            var query = BuildQuery(members);
            var row = existingByKey.GetValueOrDefault(key);

            var ownedTitles = OwnedTitles(members);
            var candidates = (await GatherCandidatesAsync(enabledProviders, query, ct))
                .Where(c => IsThisAlbum(query, ownedTitles, c))
                .ToList();
            var reconciled = AlbumTracklistReconciler.Reconcile(candidates);

            if (reconciled is null)
            {
                UpsertFailure(db, ref row, key, CanonicalAlbumStatus.NotFound,
                    opts.CanonicalAlbumNotFoundRetryDays > 0 ? now.AddDays(opts.CanonicalAlbumNotFoundRetryDays) : null, now);
            }
            else
            {
                UpsertReconciled(db, ref row, key, query, reconciled, currentSignature, now);
                fetched++;
            }

            await db.SaveChangesAsync(ct);
        }

        return fetched;
    }

    private static IQueryable<SongMetadata> OwnerMatchedAlbumSongs(MusicHoarderDbContext db) =>
        db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null
                && !s.IsSynthetic
                && s.EnrichmentStatus == EnrichmentStatus.Matched
                && s.NormalizedArtistKey != null && s.NormalizedArtistKey != ""
                && s.NormalizedAlbumKey != null && s.NormalizedAlbumKey != "");

    private static async Task<Dictionary<(string ArtistKey, string AlbumKey), List<(SongHint Hint, string? ArtistRaw, string Album)>>>
        LoadSongHintsByKeyAsync(
            MusicHoarderDbContext db,
            IReadOnlyCollection<(string ArtistKey, string AlbumKey)> keys,
            CancellationToken ct)
    {
        if (keys.Count == 0)
            return [];

        var pairSet = keys.ToHashSet();
        var artistKeys = pairSet.Select(k => k.ArtistKey).Distinct().ToList();
        var albumKeys = pairSet.Select(k => k.AlbumKey).Distinct().ToList();

        var rows = await OwnerMatchedAlbumSongs(db)
            .Where(s => artistKeys.Contains(s.NormalizedArtistKey!) && albumKeys.Contains(s.NormalizedAlbumKey!))
            .Select(s => new
            {
                ArtistKey = s.NormalizedArtistKey!,
                AlbumKey = s.NormalizedAlbumKey!,
                s.AlbumArtist,
                s.Artist,
                s.Album,
                s.Title,
                s.AcquisitionIntent,
                s.MusicBrainzReleaseId,
                s.SpotifyId,
                s.Isrc,
            })
            .ToListAsync(ct);

        var result = new Dictionary<(string ArtistKey, string AlbumKey), List<(SongHint Hint, string? ArtistRaw, string Album)>>();
        foreach (var r in rows)
        {
            var pair = (r.ArtistKey, r.AlbumKey);
            if (!pairSet.Contains(pair) || string.IsNullOrEmpty(r.Album))
                continue;

            var artistRaw = r.AlbumArtist ?? r.Artist;
            if (string.IsNullOrWhiteSpace(artistRaw))
                continue;

            if (!result.TryGetValue(pair, out var list))
            {
                list = [];
                result[pair] = list;
            }

            var hint = new SongHint(
                r.AlbumArtist, r.Artist, r.Album, r.Title, r.AcquisitionIntent,
                r.MusicBrainzReleaseId, r.SpotifyId, r.Isrc);
            list.Add((hint, artistRaw, r.Album));
        }

        return result;
    }

    /// <summary>
    /// A provider's answer counts only when it is the album these songs are tagged with: a search
    /// always returns something, and for an album the catalog does not carry that something is another
    /// album (see <see cref="CanonicalAlbumMatch"/>).
    /// </summary>
    private bool IsThisAlbum(AlbumQuery query, IReadOnlyList<string?> ownedTitles, AlbumTracklistCandidate candidate)
    {
        var opts = options.Value;
        if (CanonicalAlbumMatch.IsSameAlbum(
                query.Album, query.AlbumArtist, ownedTitles,
                candidate.Title, candidate.AlbumArtist, candidate.Tracks.Select(t => t.Title),
                opts.IdentityTitleThreshold, opts.IdentityArtistThreshold))
            return true;

        logger.LogDebug(
            "Album tracklist provider {Provider} answered {Artist} - {Album} with a different album ({CandidateArtist} - {CandidateTitle}); ignoring it",
            candidate.Source, query.AlbumArtist, query.Album, candidate.AlbumArtist, candidate.Title);
        return false;
    }

    /// <summary>
    /// Rows fetched before answers had to prove themselves can still describe another album. Each is
    /// retired the way a fetch that found nothing is — NotFound on the retry timer — so no reader trusts
    /// it any more, and the retry asks the providers again under the rule. Its display fields stay:
    /// album-fill wishlist items, and the provenance that explains them, still point at the row.
    /// <para>
    /// Valid rows are stamped with <paramref name="currentSignature"/> so future idle sweeps skip them
    /// until the match rule version or identity thresholds change. Tracks are loaded only when title
    /// matches but artist does not (the compilation / featured-artist fallback path).
    /// </para>
    /// </summary>
    private async Task RetireMismatchedAsync(
        MusicHoarderDbContext db,
        IReadOnlyList<UnvalidatedAlbum> unvalidated,
        string currentSignature,
        DateTime now,
        CancellationToken ct)
    {
        var opts = options.Value;
        var keys = unvalidated.Select(u => (u.ArtistKey, u.AlbumKey)).ToList();
        var songsByKey = await LoadSongHintsByKeyAsync(db, keys, ct);

        var validIds = new List<int>();
        var mismatched = new List<(UnvalidatedAlbum Album, AlbumQuery Query)>();
        var needsTrackCheck = new List<(UnvalidatedAlbum Album, AlbumQuery Query, List<string?> OwnedTitles)>();

        foreach (var item in unvalidated)
        {
            if (!songsByKey.TryGetValue((item.ArtistKey, item.AlbumKey), out var members) || members.Count == 0)
                continue;

            var query = BuildQuery(members);
            if (!CanonicalAlbumMatch.TitleMatches(query.Album, item.DisplayTitle, opts.IdentityTitleThreshold))
            {
                mismatched.Add((item, query));
                continue;
            }

            if (CanonicalAlbumMatch.SameArtist(query.AlbumArtist, item.DisplayArtist, opts.IdentityArtistThreshold))
            {
                validIds.Add(item.Id);
                continue;
            }

            needsTrackCheck.Add((item, query, OwnedTitles(members)));
        }

        if (needsTrackCheck.Count > 0)
        {
            var checkIds = needsTrackCheck.Select(x => x.Album.Id).ToList();
            var trackRows = await db.CanonicalAlbumTracks
                .AsNoTracking()
                .Where(t => checkIds.Contains(t.CanonicalAlbumId))
                .Select(t => new { t.CanonicalAlbumId, t.Title })
                .ToListAsync(ct);

            var titlesByAlbumId = trackRows
                .GroupBy(t => t.CanonicalAlbumId)
                .ToDictionary(g => g.Key, g => g.Select(t => (string?)t.Title).ToList());

            foreach (var (item, query, ownedTitles) in needsTrackCheck)
            {
                var candidateTitles = titlesByAlbumId.GetValueOrDefault(item.Id) ?? [];
                if (CanonicalAlbumMatch.SharesATrack(query.Album, ownedTitles, candidateTitles, opts.IdentityTitleThreshold))
                    validIds.Add(item.Id);
                else
                    mismatched.Add((item, query));
            }
        }

        if (validIds.Count == 0 && mismatched.Count == 0)
            return;

        var idsToUpdate = validIds.Concat(mismatched.Select(m => m.Album.Id)).ToList();
        var rowsById = await db.CanonicalAlbums
            .Where(a => idsToUpdate.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        var changed = 0;
        foreach (var id in validIds)
        {
            if (!rowsById.TryGetValue(id, out var row))
                continue;
            row.ValidationSignature = currentSignature;
            changed++;
        }

        foreach (var (item, query) in mismatched)
        {
            if (!rowsById.TryGetValue(item.Id, out var row))
                continue;

            logger.LogInformation(
                "Retiring the canonical album for {Artist} - {Album}: it was {DisplayArtist} - {DisplayTitle}, a different album",
                query.AlbumArtist, query.Album, row.DisplayArtist, row.DisplayTitle);
            UpsertFailure(db, ref row, (item.ArtistKey, item.AlbumKey), CanonicalAlbumStatus.NotFound,
                opts.CanonicalAlbumNotFoundRetryDays > 0 ? now.AddDays(opts.CanonicalAlbumNotFoundRetryDays) : null, now);
            changed++;
        }

        if (changed > 0)
            await db.SaveChangesAsync(ct);
    }

    private async Task<IReadOnlyList<AlbumTracklistCandidate>> GatherCandidatesAsync(
        IReadOnlyList<IAlbumTracklistProvider> enabledProviders, AlbumQuery query, CancellationToken ct)
    {
        var tasks = enabledProviders.Select(async p =>
        {
            try
            {
                return await p.FetchAsync(query, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A provider being down/rate-limited shouldn't sink the whole album — just one fewer source.
                logger.LogDebug(ex, "Album tracklist provider {Provider} failed for {Artist} - {Album}",
                    p.Source, query.AlbumArtist, query.Album);
                return null;
            }
        });

        var results = await Task.WhenAll(tasks);
        return results.Where(c => c is not null).Select(c => c!).ToList();
    }

    // What a candidate's tracklist is checked against. Album-fill downloads are left out: they exist
    // because of a canonical album, so they cannot vouch for one (see CanonicalAlbumMatch).
    private static List<string?> OwnedTitles(IEnumerable<(SongHint Hint, string? ArtistRaw, string Album)> members) =>
        members
            .Where(m => m.Hint.Intent != SongAcquisitionIntent.AlbumFill)
            .Select(m => m.Hint.Title)
            .ToList();

    private static AlbumQuery BuildQuery(List<(SongHint Hint, string? ArtistRaw, string Album)> members)
    {
        var artist = members.Select(m => m.ArtistRaw).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) ?? "";
        var album = members[0].Album;
        var hints = members.Select(m => m.Hint).ToList();

        return new AlbumQuery(
            AlbumArtist: artist,
            Album: album,
            MusicBrainzReleaseId: hints.Select(h => h.MusicBrainzReleaseId).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)),
            SpotifyTrackId: hints.Select(h => h.SpotifyId).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)),
            Isrcs: hints.Select(h => h.Isrc).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct().ToList(),
            TotalTracksHint: null);
    }

    private static void UpsertReconciled(
        MusicHoarderDbContext db, ref CanonicalAlbum? existing, (string ArtistKey, string AlbumKey) key,
        AlbumQuery query, AlbumTracklistReconciler.ReconciledTracklist r, string validationSignature, DateTime now)
    {
        var row = existing;
        if (row is null)
        {
            row = new CanonicalAlbum { ArtistKey = key.ArtistKey, AlbumKey = key.AlbumKey };
            db.CanonicalAlbums.Add(row);
            existing = row;
        }
        else
        {
            db.CanonicalAlbumTracks.RemoveRange(row.Tracks);
            row.Tracks.Clear();
        }

        row.DisplayTitle = r.Title ?? query.Album;
        row.DisplayArtist = r.AlbumArtist ?? query.AlbumArtist;
        row.Year = r.Year;
        row.CoverArtUrl = r.CoverArtUrl;
        row.ResolvedTrackCount = r.ResolvedTrackCount;
        row.TrackCountContested = r.TrackCountContested;
        row.SourcesJson = CanonicalAlbumSources.Serialize(r.Sources);
        row.Status = CanonicalAlbumStatus.Fetched;
        row.FetchedAtUtc = now;
        row.NextRetryAfterUtc = null;
        row.ValidationSignature = validationSignature;

        foreach (var t in r.Tracks)
        {
            row.Tracks.Add(new CanonicalAlbumTrack
            {
                DiscNumber = t.DiscNumber,
                TrackNumber = t.TrackNumber,
                Title = t.Title,
                DurationMs = t.DurationMs,
                MusicBrainzRecordingId = t.MusicBrainzRecordingId,
                CorroboratingProviders = t.CorroboratingProviders.Count > 0
                    ? string.Join(",", t.CorroboratingProviders)
                    : null,
                CorroborationCount = t.CorroboratingProviders.Count,
                IsContested = t.IsContested,
            });
        }
    }

    private static void UpsertFailure(
        MusicHoarderDbContext db, ref CanonicalAlbum? existing, (string ArtistKey, string AlbumKey) key,
        CanonicalAlbumStatus status, DateTime? nextRetry, DateTime checkedAt)
    {
        var row = existing;
        if (row is null)
        {
            row = new CanonicalAlbum { ArtistKey = key.ArtistKey, AlbumKey = key.AlbumKey };
            db.CanonicalAlbums.Add(row);
            existing = row;
        }

        row.Status = status;
        row.FetchedAtUtc = checkedAt;
        row.NextRetryAfterUtc = nextRetry;
        row.ValidationSignature = null;
    }

    internal static bool NeedsFetch(CanonicalAlbum? row, DateTime now, DateTime? sourcesChangedAt)
    {
        if (row is null) return true;
        return row.Status switch
        {
            CanonicalAlbumStatus.Fetched => false,
            CanonicalAlbumStatus.Pending => true,
            _ => row.NextRetryAfterUtc is null || row.NextRetryAfterUtc <= now || row.FetchedAtUtc < sourcesChangedAt,
        };
    }

    private static async Task<bool> DelayIdleAsync(int seconds, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed record UnvalidatedAlbum(
        int Id,
        string ArtistKey,
        string AlbumKey,
        string? DisplayTitle,
        string? DisplayArtist);

    private sealed record SongHint(
        string? AlbumArtist,
        string? Artist,
        string? Album,
        string? Title,
        SongAcquisitionIntent Intent,
        string? MusicBrainzReleaseId,
        string? SpotifyId,
        string? Isrc);
}
