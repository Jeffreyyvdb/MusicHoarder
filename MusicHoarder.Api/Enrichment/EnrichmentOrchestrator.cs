using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Observability;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Settings;

namespace MusicHoarder.Api.Enrichment;

public enum EnrichmentOutcome
{
    Matched,
    NeedsReview,
    Failed,
    Skipped,
}

public interface IEnrichmentOrchestrator
{
    Task<EnrichmentOutcome> ProcessSongAsync(int songId, CancellationToken ct = default);
    Task<IReadOnlySet<EnrichmentProvider>> GetEnabledProviderEnumsAsync(CancellationToken ct = default);

    /// <summary>
    /// The enabled providers that can act on <paramref name="song"/>, which are the ones
    /// <see cref="ProcessSongAsync"/> runs for it. A provider that cannot handle a song never records
    /// an attempt on it (a community tracker outside its artist allowlist), so whether every provider
    /// has had its turn is measured against this set, not the enabled one.
    /// </summary>
    Task<IReadOnlySet<EnrichmentProvider>> GetApplicableProvidersAsync(SongMetadata song, CancellationToken ct = default);

    /// <summary>
    /// Fetches LRCLIB lyrics for a single already-matched song that never had a lyrics fetch resolve
    /// (the inline fetch only fires on the run that flips a song to Matched, so an interrupted or
    /// since-fixed fetch leaves the song stranded at <see cref="LyricsStatus.NotFetched"/>). Returns
    /// true when lyrics were applied. If the song was already built, it is re-queued for an in-place
    /// re-tag so the destination file picks up the newly-fetched lyrics.
    /// </summary>
    Task<bool> FetchLyricsForSongAsync(int songId, CancellationToken ct = default);

    /// <summary>
    /// Re-queries LRCLIB for a song whose lyrics already resolved to something improvable — not found,
    /// failed, or unsynced-only — because LRCLIB is community-contributed and gains lyrics over time.
    /// Honours the per-song backoff (<see cref="SongMetadata.LyricsNextRecheckAfterUtc"/>) unless
    /// <paramref name="force"/> is set. Returns true only when the result was a genuine upgrade, in
    /// which case an already-built song is re-queued for an in-place re-tag. A re-check never clears
    /// lyrics the song already has.
    /// </summary>
    Task<bool> RecheckLyricsForSongAsync(int songId, bool force = false, CancellationToken ct = default);
}

public class EnrichmentOrchestrator : IEnrichmentOrchestrator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IEnumerable<IEnrichmentProvider> _providers;
    private readonly ILrcLibService _lrcLibService;
    private readonly IGeniusLyricsService _geniusLyricsService;
    private readonly IAppleMusicLyricsService _appleMusicLyricsService;
    private readonly IOptions<MusicEnricherOptions> _options;
    private readonly IRuntimeSettingsService _runtimeSettings;
    private readonly PipelineMetrics _metrics;
    private readonly ILogger<EnrichmentOrchestrator> _logger;
    private readonly IProviderRegistry? _providerRegistry;
    private readonly ILyricsFetcher? _lyricsFetcher;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _providerSemaphores = new();

    public EnrichmentOrchestrator(
        IServiceScopeFactory scopeFactory,
        IEnumerable<IEnrichmentProvider> providers,
        ILrcLibService lrcLibService,
        IGeniusLyricsService geniusLyricsService,
        IAppleMusicLyricsService appleMusicLyricsService,
        IOptions<MusicEnricherOptions> options,
        IRuntimeSettingsService runtimeSettings,
        PipelineMetrics metrics,
        ILogger<EnrichmentOrchestrator> logger,
        IProviderRegistry? providerRegistry = null,
        ILyricsFetcher? lyricsFetcher = null)
    {
        _scopeFactory = scopeFactory;
        _providers = providers;
        _lrcLibService = lrcLibService;
        _geniusLyricsService = geniusLyricsService;
        _appleMusicLyricsService = appleMusicLyricsService;
        _options = options;
        _runtimeSettings = runtimeSettings;
        _metrics = metrics;
        _logger = logger;
        _providerRegistry = providerRegistry;
        _lyricsFetcher = lyricsFetcher;

        InitializeSemaphores(options.Value);
    }

    public async Task<EnrichmentOutcome> ProcessSongAsync(int songId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var song = await dbContext.Songs
            .IgnoreQueryFilters()
            .Include(s => s.ProviderAttempts)
            .FirstOrDefaultAsync(s => s.Id == songId, ct);

        if (song is null || song.IsDeleted)
        {
            _logger.LogDebug("Skipping enrichment for missing/deleted song {SongId}", songId);
            return EnrichmentOutcome.Skipped;
        }

        if (song.IsManuallyApproved)
        {
            _logger.LogDebug("Skipping enrichment for manually-approved (locked) song {SongId}", songId);
            return EnrichmentOutcome.Skipped;
        }

        // A quality upgrade's download is scanned as a provisional row that the merge sweep verifies and
        // then hard-deletes; enriching it would only write rows for a song about to vanish.
        if (await dbContext.UpgradeRequests.IgnoreQueryFilters().HoldProvisionalAsync(song, ct))
        {
            _logger.LogDebug("Skipping enrichment for quality-upgrade provisional song {SongId}", songId);
            return EnrichmentOutcome.Skipped;
        }

        var enabledProviders = await GetEnabledProvidersAsync(ct).ConfigureAwait(false);
        var enabledEnums = BuildEnabledEnums(enabledProviders);

        if (enabledProviders.Count == 0)
        {
            _logger.LogDebug("No enrichment providers enabled, skipping song {SongId}", songId);
            return EnrichmentOutcome.Skipped;
        }

        var statusBefore = song.EnrichmentStatus;
        var existingAttempts = song.ProviderAttempts.ToDictionary(a => a.Provider);
        var anyProviderActed = false;

        // Run every eligible provider (no stop-at-first-match): a single provider can no
        // longer finalize a song. The final decision is made by ConsensusEvaluator below.
        // Providers match INDEPENDENTLY of one another — they read the row's own name fields and
        // the identifiers (MBID/ISRC) the *file itself* carries, never anything an earlier provider
        // discovered this pass. We used to gossip a discovered MBID/ISRC forward so a later provider
        // could do an exact lookup, but that manufactured fake corroboration: a wrong AcoustID
        // fingerprint MBID was handed to MusicBrainzWeb, which "confirmed" it by exact lookup, and
        // ConsensusEvaluator then saw two providers sharing an identifier and auto-matched the wrong
        // identity. Independence is the whole point of consensus — so two providers now only share an
        // MBID/ISRC when each arrived at it on its own.
        var applicableProviders = ApplicableProviders(enabledProviders, song).ToList();
        var providersToRun = new List<(IEnrichmentProvider Provider, EnrichmentProvider Enum)>(applicableProviders.Count);
        foreach (var candidate in applicableProviders)
        {
            if (ShouldSkipProvider(existingAttempts, candidate.Enum))
                continue;

            providersToRun.Add(candidate);
        }

        if (providersToRun.Count > 0)
        {
            anyProviderActed = true;
            song.RecordEnrichmentAttempt();

            var results = await Task.WhenAll(
                providersToRun.Select(p => RunProviderLookupAsync(p.Provider, p.Enum, song, ct)));

            foreach (var result in results)
                RecordProviderOutcome(result, song, existingAttempts);
        }

        var now = DateTime.UtcNow;
        var deferralWindow = TimeSpan.FromMinutes(_options.Value.RateLimitDeferralMinutes);
        var relaxDownloadDuration = _options.Value.RelaxDownloadDurationMismatch
            && IsDownloadOrigin(song, _options.Value.DownloadDirectory);
        var consensus = ConsensusEvaluator.Evaluate(
            song, enabledEnums, BuildIdentityOptions(), _options.Value.ConsensusCorroborationFloor,
            _options.Value.PreferOriginalRelease, now, deferralWindow, relaxDownloadDuration,
            applicableProviders.Select(p => p.Enum).ToHashSet(), _options.Value.SourceDirectory);

        // Visibility safety net: a Pending verdict that isn't waiting on a *fresh* rate-limited
        // provider means no enabled provider can act on this song at all (e.g. no fingerprint and
        // nothing searchable), or the rate-limit has gone stale. Surface it for review so it stays
        // visible in the library rather than dead-ending silently in Pending — we never force a
        // terminal Failed for unmatched/leaked tracks (the user keeps them).
        if (consensus.Status == EnrichmentStatus.Pending && !HasFreshRateLimit(song, enabledEnums, now, deferralWindow))
            consensus = consensus with { Status = EnrichmentStatus.NeedsReview };

        // Nothing ran and the verdict is unchanged → no-op. A re-run where a provider did act re-applies
        // the verdict; that is harmless because the merge is idempotent and leaves an album the split
        // healer corrected alone (MetadataMerger.HealedAlbumFields).
        if (!anyProviderActed && consensus.Status == song.EnrichmentStatus)
            return ToOutcome(song.EnrichmentStatus);

        // Stamp the algorithm version on every terminal verdict so an algorithm bump re-processes this
        // row exactly once (the startup sweep selects rows whose stamp is behind CurrentVersion). Pending
        // (incomplete) verdicts are left unstamped so they re-run until they terminalize.
        if (consensus.Status is EnrichmentStatus.Matched or EnrichmentStatus.NeedsReview or EnrichmentStatus.Failed)
            song.LastEnrichmentAlgorithmVersion = EnrichmentAlgorithm.CurrentVersion;

        // Route the winner's artist spellings through the owner's merge aliases BEFORE applying:
        // a re-enrichment must not reintroduce a variant ("JAYZ") the user already merged away
        // ("JAY-Z"). Whole-name and discrete-list mapping only — multi-artist display credits are
        // left untouched (partial rewrites inside a joined credit are riskier than the drift).
        // ResolveName enforces that: it refuses a credit SplitArtists splits ("Nas feat. AZ", "Nas
        // (feat. AZ)") and, given the winner's discrete list, one that is its joined form ("Hef met
        // Jayh" over "Hef; Jayh"), before it ever looks the name up.
        if (consensus.Status == EnrichmentStatus.Matched && consensus.Winner is not null)
        {
            // A winner built from an attempt stored before the MusicBrainz mapping took the album
            // artist from the first credit entry still carries the joined collab ("Hef met Jayh").
            if (Metadata.ArtistCreditNormalizer.LeadOfJoinedCredit(
                    consensus.Winner.AlbumArtist, Metadata.MultiValue.Split(consensus.Winner.Artists)) is { } lead)
                consensus = consensus with { Winner = consensus.Winner with { AlbumArtist = lead } };

            var aliases = await Library.ArtistAliasMap.LoadForOwnerAsync(dbContext, song.OwnerUserId, ct);
            if (!aliases.IsEmpty)
            {
                var winner = consensus.Winner;
                consensus = consensus with
                {
                    Winner = winner with
                    {
                        Artist = aliases.ResolveName(song.OwnerUserId, winner.Artist, winner.Artists) ?? winner.Artist,
                        AlbumArtist = aliases.ResolveName(song.OwnerUserId, winner.AlbumArtist, winner.Artists)
                            ?? winner.AlbumArtist,
                        Artists = aliases.MapList(song.OwnerUserId, winner.Artists) ?? winner.Artists,
                    },
                };
            }
        }

        var matched = ApplyConsensus(song, consensus, dbContext);
        if (!await dbContext.TrySaveUnlessSongsDeletedAsync([song.Id], ct))
        {
            // Deleted while its providers ran (an upgrade merge removing its provisional row).
            _logger.LogDebug("Song {SongId} was deleted during enrichment; dropping its result", song.Id);
            return EnrichmentOutcome.Skipped;
        }

        if (song.EnrichmentStatus != statusBefore && TerminalOutcomeTag(song.EnrichmentStatus) is { } outcome)
            _metrics.RecordTerminal(outcome);

        if (matched)
            await FetchLyricsForSongAsync(song, dbContext, ct);

        return ToOutcome(song.EnrichmentStatus);
    }

    // A rate-limit only justifies keeping a song Pending while it's still within the deferral
    // window. Once it's stale we let the song surface for review rather than waiting on a provider
    // that may never recover.
    private static bool HasFreshRateLimit(
        SongMetadata song, IReadOnlySet<EnrichmentProvider> enabled, DateTime now, TimeSpan deferralWindow)
        => song.ProviderAttempts.Any(a =>
            enabled.Contains(a.Provider)
            && a.Status == ProviderAttemptStatus.RateLimited
            && (a.RateLimitedSinceUtc is null || now - a.RateLimitedSinceUtc.Value <= deferralWindow));

    private static string? TerminalOutcomeTag(EnrichmentStatus status) => status switch
    {
        EnrichmentStatus.Matched => "matched",
        EnrichmentStatus.NeedsReview => "needs_review",
        EnrichmentStatus.Failed => "failed",
        _ => null,
    };

    private static EnrichmentOutcome ToOutcome(EnrichmentStatus status) => status switch
    {
        EnrichmentStatus.Matched => EnrichmentOutcome.Matched,
        EnrichmentStatus.NeedsReview => EnrichmentOutcome.NeedsReview,
        EnrichmentStatus.Failed => EnrichmentOutcome.Failed,
        _ => EnrichmentOutcome.Skipped,
    };

    private IdentityMatchOptions BuildIdentityOptions()
    {
        var o = _options.Value;
        return new IdentityMatchOptions(o.IdentityArtistThreshold, o.IdentityTitleThreshold, o.IdentityDurationDeltaSeconds);
    }

    /// <summary>
    /// True when the song was ingested from the wishlist download staging dir (Spotify-Like sync →
    /// downloader), identified by its <see cref="SongMetadata.SourcePath"/> sitting under
    /// <see cref="MusicEnricherOptions.DownloadDirectory"/>. Those files are YouTube rips stamped with a
    /// known Spotify identity, so a duration gap to the canonical master is expected — see
    /// <see cref="MusicEnricherOptions.RelaxDownloadDurationMismatch"/>.
    /// </summary>
    private static bool IsDownloadOrigin(SongMetadata song, string? downloadDirectory)
    {
        if (string.IsNullOrWhiteSpace(downloadDirectory))
            return false;

        var prefix = downloadDirectory.TrimEnd('/', '\\');
        return song.SourcePath.StartsWith(prefix + "/", StringComparison.Ordinal)
            || song.SourcePath.StartsWith(prefix + "\\", StringComparison.Ordinal);
    }

    /// <summary>
    /// Applies the consensus verdict to the row. Returns true when the song ended Matched.
    /// On NeedsReview the row's user-visible metadata is NOT overwritten — only the
    /// review bookkeeping (best candidate + confidence) is recorded.
    /// </summary>
    private bool ApplyConsensus(SongMetadata song, ConsensusEvaluator.ConsensusResult consensus, MusicHoarderDbContext dbContext)
    {
        switch (consensus.Status)
        {
            case EnrichmentStatus.Matched when consensus.Winner is not null:
                var warningsJson = consensus.Winner.MatchWarnings.Count > 0
                    ? JsonSerializer.Serialize(consensus.Winner.MatchWarnings)
                    : null;

                // Quality-aware, non-destructive merge: fill holes, keep curated values unless a
                // strong multi-provider consensus justifies an upgrade; record every change.
                var changes = MetadataMerger.ApplyMatch(
                    song, consensus.Winner, consensus.Confidence, consensus.AgreeingProviders.Count,
                    _options.Value.AutoUpgradeConfidence, warningsJson, consensus.CorroboratedFields);

                var now = DateTime.UtcNow;
                foreach (var c in changes)
                {
                    dbContext.SongMetadataChanges.Add(new SongMetadataChange
                    {
                        SongId = song.Id,
                        FieldName = c.Field,
                        OldValue = c.OldValue,
                        NewValue = c.NewValue,
                        Source = consensus.Winner.MatchedBy,
                        Confidence = consensus.Confidence,
                        CreatedAtUtc = now,
                        AppliedAtUtc = c.Applied ? now : null,
                    });
                }

                _logger.LogInformation(
                    "Enrichment matched {Track} (SongId={SongId}) by consensus of [{Providers}] confidence {Confidence:F3}; {Applied} applied, {Proposed} proposed",
                    song.TrackLabel, song.Id, string.Join(", ", consensus.AgreeingProviders), consensus.Confidence,
                    changes.Count(c => c.Applied), changes.Count(c => !c.Applied));
                return true;

            case EnrichmentStatus.NeedsReview:
                if (consensus.Winner is not null)
                {
                    var reviewWarnings = consensus.Winner.MatchWarnings.Count > 0
                        ? JsonSerializer.Serialize(consensus.Winner.MatchWarnings)
                        : null;
                    song.MarkProviderNeedsReview(consensus.Winner.MatchedBy, consensus.Confidence, reviewWarnings);
                }
                else
                {
                    song.EnrichmentStatus = EnrichmentStatus.NeedsReview;
                    song.EnrichedAtUtc = DateTime.UtcNow;
                }
                return false;

            case EnrichmentStatus.Failed:
                var failError = song.ProviderAttempts
                    .Where(a => a.Status == ProviderAttemptStatus.Failed)
                    .Select(a => a.Error)
                    .FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
                song.MarkEnrichmentFailed(failError ?? "All enabled providers failed.");
                return false;

            default:
                // Pending — incomplete picture (provider rate-limited or not all attempted yet).
                return false;
        }
    }

    public async Task<IReadOnlySet<EnrichmentProvider>> GetEnabledProviderEnumsAsync(CancellationToken ct = default)
    {
        var enabledProviders = await GetEnabledProvidersAsync(ct).ConfigureAwait(false);
        return BuildEnabledEnums(enabledProviders);
    }

    public async Task<IReadOnlySet<EnrichmentProvider>> GetApplicableProvidersAsync(
        SongMetadata song, CancellationToken ct = default)
    {
        var enabledProviders = await GetEnabledProvidersAsync(ct).ConfigureAwait(false);
        return ApplicableProviders(enabledProviders, song).Select(p => p.Enum).ToHashSet();
    }

    private static IEnumerable<(IEnrichmentProvider Provider, EnrichmentProvider Enum)> ApplicableProviders(
        IEnumerable<IEnrichmentProvider> enabledProviders, SongMetadata song)
    {
        foreach (var provider in enabledProviders)
        {
            if (provider.CanHandle(song) && MapProviderName(provider.Name) is { } providerEnum)
                yield return (provider, providerEnum);
        }
    }

    private static IReadOnlySet<EnrichmentProvider> BuildEnabledEnums(IEnumerable<IEnrichmentProvider> enabledProviders)
    {
        var set = new HashSet<EnrichmentProvider>();
        foreach (var p in enabledProviders)
        {
            var e = MapProviderName(p.Name);
            if (e is not null) set.Add(e.Value);
        }
        return set;
    }

    private sealed record ProviderLookupResult(
        IEnrichmentProvider Provider,
        EnrichmentProvider ProviderEnum,
        ProviderOutcome? Outcome,
        Exception? Exception);

    private static bool ShouldSkipProvider(
        Dictionary<EnrichmentProvider, SongProviderAttempt> existingAttempts,
        EnrichmentProvider providerEnum)
    {
        if (!existingAttempts.TryGetValue(providerEnum, out var existing))
            return false;

        // Matched candidates are kept; re-running won't improve them.
        if (existing.Status == ProviderAttemptStatus.Matched)
            return true;

        // Terminal NoMatch/Failed are retried once their cooldown elapses (catalogs grow).
        if (existing.Status is ProviderAttemptStatus.NoMatch or ProviderAttemptStatus.Failed)
        {
            if (existing.NextRetryAfterUtc is null || existing.NextRetryAfterUtc > DateTime.UtcNow)
                return true;
        }

        if (existing.Status == ProviderAttemptStatus.RateLimited
            && existing.RetryAfterUtc > DateTime.UtcNow)
            return true;

        return false;
    }

    /// <summary>
    /// Runs a single provider lookup under its per-provider semaphore without mutating
    /// <see cref="SongMetadata.ProviderAttempts"/> or <c>existingAttempts</c>. Non-cancellation
    /// exceptions are captured in the returned result so sibling providers can complete.
    /// </summary>
    private async Task<ProviderLookupResult> RunProviderLookupAsync(
        IEnrichmentProvider provider,
        EnrichmentProvider providerEnum,
        SongMetadata song,
        CancellationToken ct)
    {
        var semaphore = GetProviderSemaphore(provider.Name);
        await semaphore.WaitAsync(ct);
        try
        {
            var outcome = await provider.TryEnrichAsync(song, ct);
            return new ProviderLookupResult(provider, providerEnum, outcome, Exception: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProviderLookupResult(provider, providerEnum, Outcome: null, Exception: ex);
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>
    /// Records a completed provider lookup onto <paramref name="song"/> on the single orchestrator
    /// continuation. Does NOT mutate the song's metadata fields — the row decision is deferred to
    /// <see cref="ConsensusEvaluator"/>. A <see cref="ProviderMatched"/> is always stored as a
    /// <see cref="ProviderAttemptStatus.Matched"/> attempt with its candidate JSON (the candidate's
    /// own RecommendedStatus is preserved in the JSON for the evaluator to weigh).
    /// </summary>
    private void RecordProviderOutcome(
        ProviderLookupResult lookup,
        SongMetadata song,
        Dictionary<EnrichmentProvider, SongProviderAttempt> existingAttempts)
    {
        var provider = lookup.Provider;
        var providerEnum = lookup.ProviderEnum;

        // The term the provider searched, for the review timeline (what was queried + click-through).
        var searchQuery = ProviderSearchQuery.For(providerEnum, song, _options.Value.SourceDirectory);

        if (lookup.Exception is { } ex)
        {
            _logger.LogWarning(ex, "Provider {Provider} threw for {Track} (SongId={SongId})",
                provider.Name, song.TrackLabel, song.Id);

            UpsertAttempt(song, providerEnum, ProviderAttemptStatus.Failed,
                error: ex.Message, existingAttempts: existingAttempts,
                nextRetryAfterUtc: CooldownFor(ProviderAttemptStatus.Failed), searchQuery: searchQuery);
            return;
        }

        switch (lookup.Outcome)
        {
            case ProviderRateLimited rl:
                _logger.LogInformation("Provider {Provider} rate-limited for {Track} (SongId={SongId}), retry after {Delay}s",
                    provider.Name, song.TrackLabel, song.Id, rl.RetryAfter.TotalSeconds);
                UpsertAttempt(song, providerEnum, ProviderAttemptStatus.RateLimited,
                    retryAfterUtc: DateTime.UtcNow + rl.RetryAfter, existingAttempts: existingAttempts,
                    searchQuery: searchQuery);
                return;

            case ProviderNoMatch noMatch:
                _logger.LogDebug("Provider {Provider} returned no match for {Track} (SongId={SongId})",
                    provider.Name, song.TrackLabel, song.Id);
                var noMatchJson = noMatch.BestCandidate is { } candidate
                    ? SerializeResult(candidate)
                    : null;
                UpsertAttempt(song, providerEnum, ProviderAttemptStatus.NoMatch,
                    matchedDataJson: noMatchJson, existingAttempts: existingAttempts,
                    nextRetryAfterUtc: CooldownFor(ProviderAttemptStatus.NoMatch), searchQuery: searchQuery);
                return;

            case ProviderMatched matched:
                _logger.LogDebug(
                    "Provider {Provider} produced a candidate for {Track} (SongId={SongId}), confidence={Confidence:F3}, recommends={Recommended}",
                    provider.Name, song.TrackLabel, song.Id, matched.Result.MatchConfidence, matched.Result.RecommendedStatus);
                UpsertAttempt(song, providerEnum, ProviderAttemptStatus.Matched,
                    matchedDataJson: SerializeResult(matched.Result), existingAttempts: existingAttempts,
                    searchQuery: searchQuery);
                return;

            default:
                return;
        }
    }

    private static void UpsertAttempt(
        SongMetadata song,
        EnrichmentProvider provider,
        ProviderAttemptStatus status,
        DateTime? retryAfterUtc = null,
        DateTime? nextRetryAfterUtc = null,
        string? matchedDataJson = null,
        string? error = null,
        string? searchQuery = null,
        Dictionary<EnrichmentProvider, SongProviderAttempt>? existingAttempts = null)
    {
        var now = DateTime.UtcNow;
        if (existingAttempts is not null && existingAttempts.TryGetValue(provider, out var existing))
        {
            existing.Status = status;
            existing.AttemptedAtUtc = now;
            existing.RetryAfterUtc = retryAfterUtc;
            existing.NextRetryAfterUtc = nextRetryAfterUtc;
            // Preserve the first-rate-limited time across repeats; clear it once the provider answers.
            existing.RateLimitedSinceUtc = status == ProviderAttemptStatus.RateLimited
                ? existing.RateLimitedSinceUtc ?? now
                : null;
            existing.MatchedDataJson = matchedDataJson;
            existing.Error = error;
            existing.SearchQuery = searchQuery;
        }
        else
        {
            var attempt = new SongProviderAttempt
            {
                SongId = song.Id,
                Provider = provider,
                Status = status,
                AttemptedAtUtc = now,
                RetryAfterUtc = retryAfterUtc,
                NextRetryAfterUtc = nextRetryAfterUtc,
                RateLimitedSinceUtc = status == ProviderAttemptStatus.RateLimited ? now : null,
                MatchedDataJson = matchedDataJson,
                Error = error,
                SearchQuery = searchQuery,
            };
            song.ProviderAttempts.Add(attempt);
            existingAttempts?.TryAdd(provider, attempt);
        }
    }

    private DateTime? CooldownFor(ProviderAttemptStatus status)
    {
        var o = _options.Value;
        return status switch
        {
            ProviderAttemptStatus.NoMatch => o.EnrichmentNoMatchRetryDays > 0
                ? DateTime.UtcNow.AddDays(o.EnrichmentNoMatchRetryDays) : null,
            ProviderAttemptStatus.Failed => o.EnrichmentFailedRetryDays > 0
                ? DateTime.UtcNow.AddDays(o.EnrichmentFailedRetryDays) : null,
            _ => null,
        };
    }

    private async Task<IReadOnlyList<IEnrichmentProvider>> GetEnabledProvidersAsync(CancellationToken ct)
    {
        if (_providerRegistry is not null)
        {
            return await _providerRegistry
                .GetEnabledAsync(ProviderCategory.Enrichment, _providers, p => p.ModuleId, ct)
                .ConfigureAwait(false);
        }

        var effective = await _runtimeSettings.GetAsync(ct).ConfigureAwait(false);
        return _providers
            .Where(p => IsProviderEnabled(p, effective))
            .OrderBy(p => p.Priority)
            .ToList();
    }

    private bool IsProviderEnabled(IEnrichmentProvider provider, EffectiveSettings effective)
    {
        return provider.Name switch
        {
            "AcoustID" => effective.EnableAcoustIdProvider,
            "MusicBrainzWeb" => effective.EnableMusicBrainzWebProvider,
            "SpotifyAPI" => effective.EnableSpotifyApiProvider,
            "Tracker" => effective.EnableTrackerProvider,
            "Deezer" => effective.EnableDeezerProvider,
            "AppleMusic" => effective.EnableAppleMusicProvider,
            // Config-only toggle (no runtime/DB setting): the yetracker is a static local catalog.
            "YeTracker" => _options.Value.EnableYeTrackerProvider,
            _ => true
        };
    }

    internal static EnrichmentProvider? MapProviderName(string name) => name switch
    {
        "AcoustID" => EnrichmentProvider.AcoustID,
        "SpotifyAPI" => EnrichmentProvider.SpotifyAPI,
        "MusicBrainzWeb" => EnrichmentProvider.MusicBrainzWeb,
        "Tracker" => EnrichmentProvider.Tracker,
        "Deezer" => EnrichmentProvider.Deezer,
        "AppleMusic" => EnrichmentProvider.AppleMusic,
        "YeTracker" => EnrichmentProvider.YeTracker,
        _ => null
    };

    private void InitializeSemaphores(MusicEnricherOptions opts)
    {
        _providerSemaphores["AcoustID"] = new SemaphoreSlim(opts.AcoustIdConcurrency, opts.AcoustIdConcurrency);
        _providerSemaphores["SpotifyAPI"] = new SemaphoreSlim(opts.SpotifyApiConcurrency, opts.SpotifyApiConcurrency);
        _providerSemaphores["MusicBrainzWeb"] = new SemaphoreSlim(1, 1);
        _providerSemaphores["Tracker"] = new SemaphoreSlim(1, 1);
        _providerSemaphores["YeTracker"] = new SemaphoreSlim(1, 1);
        _providerSemaphores["Deezer"] = new SemaphoreSlim(opts.DeezerConcurrency, opts.DeezerConcurrency);
        _providerSemaphores["AppleMusic"] = new SemaphoreSlim(opts.AppleMusicConcurrency, opts.AppleMusicConcurrency);
    }

    private SemaphoreSlim GetProviderSemaphore(string providerName) =>
        _providerSemaphores.GetOrAdd(providerName, _ => new SemaphoreSlim(1, 1));

    private static string SerializeResult(EnrichmentProviderResult result) =>
        JsonSerializer.Serialize(result);

    public async Task<bool> FetchLyricsForSongAsync(int songId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var song = await dbContext.Songs
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == songId, ct);

        if (song is null || !song.IsReadyForLyricsFetch)
            return false;

        // An already-built file was tagged without these lyrics, so it is re-tagged in place in the same
        // save (the inline path runs pre-build, so it never does this).
        return await FetchLyricsForSongAsync(song, dbContext, ct, retagIfBuilt: true)
            && song.LyricsStatus == LyricsStatus.Fetched;
    }

    /// <summary>
    /// Records the free (arithmetic, no-API) timing verdict for a song that just gained synced lyrics. Costs
    /// nothing, so it runs on every fetch rather than on a sweep — a Suspect verdict is what later makes the
    /// paid AI probe eligible. See <see cref="LyricsTimingValidator"/>.
    /// </summary>
    private void ApplyFreeTimingCheck(SongMetadata song)
    {
        if (string.IsNullOrWhiteSpace(song.SyncedLyrics))
            return;

        var verdict = LyricsTimingValidator.Check(song);
        song.ApplyLyricsSyncVerdict(verdict.Status, verdict.Issue);

        if (verdict.Status == LyricsSyncStatus.Suspect)
        {
            _logger.LogInformation(
                "Lyrics timing looks wrong for {Track} (SongId={SongId}): {Issue}",
                song.TrackLabel, song.Id, verdict.Issue);
        }
    }

    private async Task<LyricsFetchOutcome> FetchFromSourcesAsync(SongMetadata song, bool songHasNoLyrics, CancellationToken ct)
    {
        if (_lyricsFetcher is not null)
            return await _lyricsFetcher.FetchAsync(song, songHasNoLyrics, ct).ConfigureAwait(false);

        var registry = _providerRegistry ?? new StaticProviderRegistry()
            .Register(ProviderModuleIds.LyricsLrcLib, ProviderCategory.Lyrics, 100, true)
            .Register(ProviderModuleIds.LyricsAppleMusic, ProviderCategory.Lyrics, 200, _options.Value.EnableAppleMusicLyrics)
            .Register(ProviderModuleIds.LyricsGenius, ProviderCategory.Lyrics, 300, _options.Value.EnableGeniusLyrics);

        var fetcher = new LyricsFetcher(
            [
                new LrcLibLyricsProvider(_lrcLibService),
                new AppleMusicLyricsProvider(_appleMusicLyricsService),
                new GeniusLyricsProvider(_geniusLyricsService),
            ],
            registry);
        return await fetcher.FetchAsync(song, songHasNoLyrics, ct).ConfigureAwait(false);
    }

    /// <returns>Whether the answer was stored (false when the song stopped needing it meanwhile).</returns>
    private async Task<bool> FetchLyricsForSongAsync(
        SongMetadata song, MusicHoarderDbContext dbContext, CancellationToken ct, bool retagIfBuilt = false)
    {
        if (!song.IsReadyForLyricsFetch)
        {
            _logger.LogDebug("Skipping lyrics fetch for {Track} (SongId={SongId}): not eligible (status={LyricsStatus})",
                song.TrackLabel, song.Id, song.LyricsStatus);
            return false;
        }

        var attemptedAt = DateTime.UtcNow;
        LyricsFetchOutcome? outcome = null;
        Exception? failure = null;
        try
        {
            outcome = await FetchFromSourcesAsync(song, songHasNoLyrics: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (failure is null && outcome is { Skipped: true })
        {
            _logger.LogDebug("Skipping lyrics fetch for {Track} (SongId={SongId}): all lyrics providers are disabled",
                song.TrackLabel, song.Id);
            return false;
        }

        var result = outcome?.Result;

        // The lookup takes seconds, in which "Sync with AI" may have stored words it found itself, so the
        // answer is applied to the song as it is now.
        return await dbContext.UpdateLatestAsync(song, () =>
        {
            if (!song.IsReadyForLyricsFetch)
                return false;

            var wasBuilt = song.LibraryBuildStatus == LibraryBuildStatus.Done;
            var effectiveBefore = (song.EffectiveSyncedLyrics, song.EffectivePlainLyrics);

            if (failure is not null)
            {
                song.MarkLyricsFailed();
                _logger.LogWarning(failure, "Lyrics fetch failed for {Track} (SongId={SongId})", song.TrackLabel, song.Id);
            }
            else if (result is null)
            {
                song.MarkLyricsNotFound();
                _logger.LogDebug("No lyrics found for {Track} (SongId={SongId})", song.TrackLabel, song.Id);
            }
            else if (result.IsInstrumental)
            {
                song.ApplyLyricsResult(null, null, true, result.LrclibId, result.DurationSeconds);
                _logger.LogInformation("Lyrics: instrumental confirmed for {Track} (SongId={SongId})", song.TrackLabel, song.Id);
            }
            else
            {
                song.ApplyLyricsResult(
                    result.SyncedLyrics, result.PlainLyrics, false, result.LrclibId, result.DurationSeconds,
                    result.Origin, result.GeniusSongId);
                ApplyFreeTimingCheck(song);
                var kind = result.SyncedLyrics is not null ? "synced" : "plain";
                _logger.LogInformation("Lyrics: fetched ({Kind}) for {Track} (SongId={SongId})", kind, song.TrackLabel, song.Id);
            }

            RecordLyricsAttempt(song, attemptedAt);

            // Re-tagged in this same save, before the rebuild interceptor sees the lyrics change, so the
            // destination path the re-tag keeps is the real one.
            if (retagIfBuilt && wasBuilt && (song.EffectiveSyncedLyrics, song.EffectivePlainLyrics) != effectiveBefore)
                song.RequeueForRetag();
            return true;
        }, ct);
    }

    public async Task<bool> RecheckLyricsForSongAsync(int songId, bool force = false, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var song = await dbContext.Songs
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == songId, ct);

        if (song is null || !song.IsLyricsRecheckCandidate)
            return false;

        // A forced re-check (user pressed the button) ignores the backoff but still records the attempt,
        // so hammering it doesn't reset the ladder for the sweep. A null schedule is due now — see
        // EnrichmentQueries.WhereReadyForLyricsRecheck.
        if (!force && song.LyricsNextRecheckAfterUtc > DateTime.UtcNow)
            return false;

        var attemptedAt = DateTime.UtcNow;
        LyricsFetchOutcome? outcome = null;
        try
        {
            var songHasNoLyrics = string.IsNullOrWhiteSpace(song.SyncedLyrics) && string.IsNullOrWhiteSpace(song.PlainLyrics);
            outcome = await FetchFromSourcesAsync(song, songHasNoLyrics, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A transient LRCLIB failure must not downgrade the stored lyrics — only the attempt is
            // recorded, which pushes the next re-check out by one rung of the backoff.
            _logger.LogWarning(ex, "Lyrics re-check failed for {Track} (SongId={SongId})", song.TrackLabel, song.Id);
        }

        if (outcome is { Skipped: true })
            return false;

        var result = outcome?.Result;

        // The lookup takes seconds, in which the AI sync may have saved the song (an instrumental mark, a
        // transcription), so the answer is applied to the song as it is now.
        var improved = false;
        await dbContext.UpdateLatestAsync(song, () =>
        {
            // Reset, deleted or resolved by someone else meanwhile: this lookup no longer counts.
            if (!song.IsLyricsRecheckCandidate)
                return false;

            var wasBuilt = song.LibraryBuildStatus == LibraryBuildStatus.Done;
            improved = result is not null
                && song.TryApplyLyricsUpgrade(
                    result.SyncedLyrics, result.PlainLyrics, result.IsInstrumental, result.LrclibId, result.DurationSeconds,
                    result.Origin, result.GeniusSongId);

            if (improved)
            {
                ApplyFreeTimingCheck(song);
                var kind = song.LyricsStatus == LyricsStatus.Instrumental
                    ? "instrumental"
                    : song.SyncedLyrics is not null ? "synced" : "plain";
                _logger.LogInformation(
                    "Lyrics re-check upgraded {Track} (SongId={SongId}) to {Kind} on attempt {Attempt}",
                    song.TrackLabel, song.Id, kind, song.LyricsFetchAttempts + 1);
            }

            RecordLyricsAttempt(song, attemptedAt);

            if (improved && wasBuilt)
                song.RequeueForRetag();
            return true;
        }, ct);
        return improved;
    }

    private void RecordLyricsAttempt(SongMetadata song, DateTime attemptedAt)
    {
        var opts = _options.Value;
        song.RecordLyricsAttempt(
            attemptedAt,
            opts.LyricsRecheckCooldownDays,
            opts.LyricsRecheckMaxCooldownDays);
    }
}
