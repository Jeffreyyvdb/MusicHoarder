using System.Text.Json;
using System.Text.RegularExpressions;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Decides a song's overall <see cref="EnrichmentStatus"/> from the set of provider
/// attempts by <b>agreement</b> rather than trusting any single provider:
/// <list type="bullet">
/// <item>≥2 independent providers landing on the same identity → <c>Matched</c>.</item>
/// <item>A single <i>name-based</i> provider (Spotify / MusicBrainz) that recommended
/// <c>Matched</c> on its own (tuned) thresholds → <c>Matched</c>.</item>
/// <item>A confident community-tracker match (unreleased / leaks the mainstream catalogs lack,
/// so they can never corroborate) that recommended <c>Matched</c> → <c>Matched</c>.</item>
/// <item>A lone fingerprint match stands only when unambiguous, uncontradicted and every
/// applicable provider has answered; otherwise it needs review.</item>
/// </list>
/// </summary>
public static partial class ConsensusEvaluator
{
    /// <summary>Minimum own-confidence for a candidate to act as a corroborating vote.</summary>
    public const double DefaultCorroborationFloor = 0.5;

    public static readonly IdentityMatchOptions DefaultIdentityOptions = IdentityMatchOptions.Default;

    public sealed record ConsensusResult(
        EnrichmentStatus Status,
        EnrichmentProviderResult? Winner,
        double Confidence,
        IReadOnlyList<EnrichmentProvider> AgreeingProviders,
        /// <summary>
        /// Album-level fields (Album, Year, TrackNumber …) the agreeing cluster corroborated — ≥2
        /// providers landed on the same value. The merger may auto-overwrite a good embedded tag only
        /// for these; non-corroborated album fields are proposed, not applied. Null for non-cluster
        /// verdicts (solo provider / fingerprint / tracker), which carry no release corroboration.
        /// </summary>
        IReadOnlySet<string>? CorroboratedFields = null);

    internal sealed record Candidate(
        EnrichmentProvider Provider,
        EnrichmentProviderResult Result,
        ProviderIdentity Identity,
        bool IsNameBased,
        double Confidence);

    /// <summary>Max time a song waits on a rate-limited provider before finalizing on the rest.</summary>
    public static readonly TimeSpan DefaultRateLimitDeferral = TimeSpan.FromMinutes(30);

    /// <param name="applicableProviders">The enabled providers that can act on this song, which are
    /// the ones that must have had their turn before the picture is complete. A community tracker
    /// records no attempt on a song outside its artist allowlist, so waiting on every enabled
    /// provider would keep such a song incomplete forever. Defaults to
    /// <paramref name="enabledProviders"/>.</param>
    /// <param name="sourceRoot">The library's source directory. When given, a lone fingerprint may only
    /// stand alone on an untagged file whose path names the same song (see
    /// <see cref="TrySoloFingerprintMatch"/>).</param>
    public static ConsensusResult Evaluate(
        SongMetadata song,
        IReadOnlySet<EnrichmentProvider> enabledProviders,
        IdentityMatchOptions identityOptions,
        double corroborationFloor = DefaultCorroborationFloor,
        bool preferOriginalRelease = true,
        DateTime? utcNow = null,
        TimeSpan? maxRateLimitDeferral = null,
        bool relaxDownloadDurationMismatch = false,
        IReadOnlySet<EnrichmentProvider>? applicableProviders = null,
        string? sourceRoot = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var deferralWindow = maxRateLimitDeferral ?? DefaultRateLimitDeferral;

        var verdict = EvaluateInternal(
            song, enabledProviders, applicableProviders ?? enabledProviders, identityOptions, corroborationFloor,
            preferOriginalRelease, now, deferralWindow, relaxDownloadDurationMismatch, sourceRoot);

        // A confident verdict the answered providers already reached stands — never block a build
        // waiting on a provider that may never recover (e.g. iTunes throttling a shared IP). A
        // weaker (non-Matched) verdict keeps waiting, but only while the rate-limit is still within
        // the deferral window; past it we finalize on whatever answered so a persistently throttled
        // provider can't stall enrichment forever.
        if (verdict.Status == EnrichmentStatus.Matched)
            return verdict;

        var hasFreshRateLimit = song.ProviderAttempts.Any(a =>
            enabledProviders.Contains(a.Provider)
            && a.Status == ProviderAttemptStatus.RateLimited
            && IsRateLimitFresh(a, now, deferralWindow));

        return hasFreshRateLimit
            ? new ConsensusResult(EnrichmentStatus.Pending, null, 0, [])
            : verdict;
    }

    /// <summary>True while a rate-limited attempt is still within the deferral window (or has no
    /// recorded start, treated as just-begun). Stale rate-limits are ignored so consensus finalizes.</summary>
    private static bool IsRateLimitFresh(SongProviderAttempt attempt, DateTime now, TimeSpan window)
        => attempt.RateLimitedSinceUtc is null || now - attempt.RateLimitedSinceUtc.Value <= window;

    private static ConsensusResult EvaluateInternal(
        SongMetadata song,
        IReadOnlySet<EnrichmentProvider> enabledProviders,
        IReadOnlySet<EnrichmentProvider> applicableProviders,
        IdentityMatchOptions identityOptions,
        double corroborationFloor,
        bool preferOriginalRelease,
        DateTime now,
        TimeSpan deferralWindow,
        bool relaxDownloadDurationMismatch,
        string? sourceRoot)
    {
        if (enabledProviders.Count == 0)
            return new ConsensusResult(EnrichmentStatus.NeedsReview, null, 0, []);

        var attempts = song.ProviderAttempts
            .Where(a => enabledProviders.Contains(a.Provider))
            .ToList();

        if (attempts.Count == 0)
            return new ConsensusResult(EnrichmentStatus.Pending, null, 0, []);

        // Strong preference: a confident community-tracker match is authoritative for the artists
        // it covers (the tracker only fires for its allowlist, e.g. Juice WRLD). Those catalogs
        // carry leaks / alternate versions / leaked albums the mainstream services lack, so when
        // the tracker confidently matched we prefer it outright — ahead of a mainstream
        // multi-provider consensus, and without waiting on a rate-limited mainstream provider.
        var trackerWinner = TryTrackerPreference(attempts, enabledProviders, corroborationFloor);
        if (trackerWinner is not null)
            return trackerWinner;

        // A rate-limited provider leaves the picture incomplete, but that's handled by the caller
        // (Evaluate) which defers a non-Matched verdict only while the rate-limit is fresh. Here we
        // simply evaluate on whatever answered — a rate-limited attempt carries no MatchedDataJson,
        // so it never forms a candidate below.
        var candidates = BuildCandidates(attempts);

        // A provider has "had its turn" once it reached a terminal status — or once its rate-limit
        // has gone stale (waiting longer won't help), so the picture is treated as complete and a
        // terminal verdict (NeedsReview/Failed) can be reached instead of deferring indefinitely.
        var allAttempted = applicableProviders.All(p =>
            attempts.Any(a => a.Provider == p &&
                (a.Status is ProviderAttemptStatus.Matched
                    or ProviderAttemptStatus.NoMatch
                    or ProviderAttemptStatus.Failed
                || (a.Status == ProviderAttemptStatus.RateLimited && !IsRateLimitFresh(a, now, deferralWindow)))));

        if (candidates.Count == 0)
        {
            if (!allAttempted)
                return new ConsensusResult(EnrichmentStatus.Pending, null, 0, []);
            var anyFailed = attempts.Any(a =>
                applicableProviders.Contains(a.Provider) && a.Status == ProviderAttemptStatus.Failed);
            return new ConsensusResult(
                anyFailed ? EnrichmentStatus.Failed : EnrichmentStatus.NeedsReview, null, 0, []);
        }

        // Only candidates confident enough to corroborate take part in the precedence ladder below.
        var strong = candidates.Where(c => c.Confidence >= corroborationFloor).ToList();

        // Precedence ladder: each tier reaches a verdict or abstains (returns null) so the next tier
        // decides. In order: (1) ≥2 providers agreeing on one identity, (2) a lone confident
        // name-based provider, (3) a lone clean fingerprint (only once every provider has had its
        // turn, so a name-based dissenter could weigh in first), otherwise (4) review / keep pending.
        // (A confident community-tracker match is handled with top precedence above the ladder.)
        return TryMultiProviderConsensus(
                strong, song, identityOptions, preferOriginalRelease, relaxDownloadDurationMismatch)
            ?? TrySoloNameBasedMatch(strong, identityOptions)
            ?? (allAttempted ? TrySoloFingerprintMatch(strong, song, identityOptions, sourceRoot) : null)
            ?? FinalizeReviewOrPending(candidates, allAttempted);
    }

    /// <summary>
    /// Materializes the vote-eligible candidates from the enabled providers' attempts: every attempt
    /// that terminally matched and carries a deserializable payload becomes one <see cref="Candidate"/>.
    /// A rate-limited attempt carries no <c>MatchedDataJson</c>, so it never forms a candidate.
    /// </summary>
    private static List<Candidate> BuildCandidates(IEnumerable<SongProviderAttempt> attempts)
    {
        var candidates = new List<Candidate>();
        foreach (var attempt in attempts)
        {
            if (attempt.Status != ProviderAttemptStatus.Matched || attempt.MatchedDataJson is null)
                continue;

            var result = TryDeserialize(attempt.MatchedDataJson);
            if (result is null)
                continue;

            candidates.Add(CreateCandidate(attempt.Provider, result));
        }

        return candidates;
    }

    /// <summary>Builds a vote-eligible <see cref="Candidate"/> from a provider's deserialized match.</summary>
    internal static Candidate CreateCandidate(EnrichmentProvider provider, EnrichmentProviderResult result)
        => new(provider, result, ToIdentity(result), IsNameBased(provider), result.MatchConfidence);

    /// <summary>
    /// Tier 1 — multi-provider corroboration. Clusters the vote-eligible candidates by identity
    /// agreement and, when the best cluster carries ≥2 distinct providers, promotes it to
    /// <see cref="EnrichmentStatus.Matched"/> — re-deriving the album-level fields from the whole
    /// cluster rather than the lone identity winner. It is instead sent to review when the identity
    /// winner carries a blocking warning (the corroborated recording contradicts the file's own tags)
    /// or when a clean name-based provider confidently landed on a different identity (a genuine
    /// dissent, not corroboration to ignore). Abstains (returns null) when no cluster reaches two
    /// distinct providers.
    /// </summary>
    private static ConsensusResult? TryMultiProviderConsensus(
        List<Candidate> strong,
        SongMetadata song,
        IdentityMatchOptions identityOptions,
        bool preferOriginalRelease,
        bool relaxDownloadDurationMismatch)
    {
        var bestCluster = BuildBestCluster(strong, identityOptions);
        if (bestCluster is null)
            return null;

        var distinctProviders = bestCluster.Select(c => c.Provider).Distinct().ToList();
        if (distinctProviders.Count < 2)
            return null;

        var winner = bestCluster
            .OrderByDescending(c => c.IsNameBased)
            .ThenByDescending(c => c.Confidence)
            .First();

        // The cluster agreed on an identity, but that's not enough to auto-match if the identity
        // itself contradicts the file. A blocking warning on the winner (e.g. title_mismatch /
        // artist_mismatch) means the chosen recording disagrees with the file's own self-consistent
        // tags — exactly the symptom of a wrong fingerprint that several providers echoed. Send it to
        // review instead of silently overwriting.
        //
        // Exception for download-origin files (wishlist / Spotify-Like sync): they're fetched from
        // YouTube and stamped with a known Spotify identity, so their audio length routinely differs
        // from the canonical master (intro/outro/padding). When duration_mismatch is the *only*
        // blocking warning and the cluster strongly corroborates the identity — AcoustID resolved the
        // file's own audio to this recording, or ≥2 providers carry the same ISRC — the delta is
        // padding, not a wrong match, so we let it auto-match (the warning stays on the row as advisory).
        var blockingWarnings = winner.Result.MatchWarnings.Where(MatchWarnings.IsBlocking).ToList();
        var durationIsAdvisory = relaxDownloadDurationMismatch
            && blockingWarnings.Count > 0
            && blockingWarnings.All(w => w == MatchWarnings.DurationMismatch)
            && HasStrongDurationCorroboration(bestCluster);
        if (blockingWarnings.Count > 0 && !durationIsAdvisory)
        {
            return new ConsensusResult(
                EnrichmentStatus.NeedsReview, winner.Result, CombineConfidence(bestCluster),
                distinctProviders);
        }

        // A clean, independent name-based provider that confidently landed on a *different* identity
        // is a genuine conflict — not corroboration to ignore. (Apple Music matching the correct song
        // at confidence 1.0 with no warnings shouldn't lose to a cluster that formed around a
        // different, mistaken recording.) Defer to review rather than auto-matching the cluster over a
        // clean dissenter.
        var contradictedByClean = strong.Any(c =>
            !bestCluster.Any(m => ReferenceEquals(m, c))
            && c.IsNameBased
            && c.Result.RecommendedStatus == EnrichmentStatus.Matched
            && !MatchWarnings.AnyBlocking(c.Result.MatchWarnings)
            && !c.Identity.AgreesWith(winner.Identity, identityOptions));
        if (contradictedByClean)
        {
            return new ConsensusResult(
                EnrichmentStatus.NeedsReview, winner.Result, CombineConfidence(bestCluster),
                distinctProviders);
        }

        // The cluster agreed on the *recording*; it may still disagree on which *release* (original
        // album vs. a later compilation) that recording belongs to. Re-derive the album-level fields
        // by corroborating across the whole cluster instead of trusting the single identity winner,
        // and tell the merger which of those fields ≥2 providers actually backed (so a good embedded
        // album/year isn't overwritten on a lone vote).
        var release = ReleaseSelector.Select(
            bestCluster.Select(c => c.Result).ToList(), song.Album, song.Year, preferOriginalRelease);
        var finalWinner = OverlayDiscreteArtists(ApplyRelease(winner.Result, release), bestCluster);

        return new ConsensusResult(
            EnrichmentStatus.Matched, finalWinner, CombineConfidence(bestCluster),
            distinctProviders, release.CorroboratedFields);
    }

    /// <summary>
    /// Tier 2 — a lone name-based provider (Spotify / MusicBrainz / Deezer / Apple Music) that matched
    /// on its own tuned thresholds may stand alone, but only if no other strong candidate landed on a
    /// *different* identity. Two name-based providers that confidently disagree are a genuine conflict
    /// that belongs in review, not an auto-match to whichever happened to score higher. (Candidates
    /// that agree would already have been promoted as a multi-provider cluster in tier 1, so any other
    /// strong candidate reaching here necessarily contradicts.) A candidate whose identity was only
    /// guessed from the file path (identity_unverified) is excluded: it must be corroborated by a
    /// second provider before it can match. Abstains (returns null) when no clean solo name-based
    /// match exists or one is contradicted.
    /// </summary>
    private static ConsensusResult? TrySoloNameBasedMatch(
        List<Candidate> strong, IdentityMatchOptions identityOptions)
    {
        var soloNameBased = strong
            .Where(c => c.IsNameBased
                && c.Result.RecommendedStatus == EnrichmentStatus.Matched
                && !c.Result.MatchWarnings.Contains(MatchWarnings.IdentityUnverified))
            .OrderByDescending(c => c.Confidence)
            .FirstOrDefault();
        if (soloNameBased is null)
            return null;

        var contradictedByOther = strong.Any(c =>
            !ReferenceEquals(c, soloNameBased)
            && !c.Identity.AgreesWith(soloNameBased.Identity, identityOptions));

        return contradictedByOther
            ? null
            : new ConsensusResult(
                EnrichmentStatus.Matched, soloNameBased.Result, soloNameBased.Confidence,
                [soloNameBased.Provider]);
    }

    /// <summary>
    /// Tier 3 — a clean, *unambiguous* fingerprint match (AcoustID) is acoustically authoritative and
    /// may stand alone. The caller only reaches this tier once every applicable provider has had its
    /// turn, so a corroborator/contradictor already got the chance to weigh in. Requires a
    /// single candidate (an ambiguous fingerprint that resolved to several recordings — flagged
    /// multiple_candidates — still goes to review) and no other strong candidate landing on a
    /// different identity. An untagged file's artist and title come from its path: a fingerprint naming
    /// something else doesn't contradict that guess, but it can't stand alone on it either, or a leak the
    /// fingerprint mistakes for a released song is silently retitled. This is judged here, against the
    /// row as it is now, because a stored fingerprint match is kept and never re-validated. Abstains
    /// (returns null) otherwise.
    /// </summary>
    private static ConsensusResult? TrySoloFingerprintMatch(
        List<Candidate> strong, SongMetadata song, IdentityMatchOptions identityOptions, string? sourceRoot)
    {
        var soloFingerprint = strong
            .Where(c => !c.IsNameBased
                && c.Result.RecommendedStatus == EnrichmentStatus.Matched
                && !c.Result.MatchWarnings.Contains("multiple_candidates"))
            .OrderByDescending(c => c.Confidence)
            .FirstOrDefault();
        if (soloFingerprint is null)
            return null;

        // Don't stand alone if another strong candidate landed on a *different* identity (a
        // different version/recording, or a leak the tracker knows that the fingerprint mistakes
        // for a released song) — that genuine conflict belongs in review.
        var contradictedByOther = strong.Any(c =>
            c.Provider != soloFingerprint.Provider
            && !c.Identity.AgreesWith(soloFingerprint.Identity, identityOptions));

        if (contradictedByOther)
            return null;

        if (sourceRoot is not null
            && !PathNamesTheMatch(SongSearchText.ResolveDetailed(song, sourceRoot), soloFingerprint.Result))
            return null;

        return new ConsensusResult(
            EnrichmentStatus.Matched, soloFingerprint.Result, soloFingerprint.Confidence,
            [soloFingerprint.Provider]);
    }

    // A name agrees with the path as spelled ("AC/DC" and an "AC-DC" folder both read "acdc"), or with
    // dashes folded to spaces on both sides, as the path query folds them ("Anti-Hero" and "Anti Hero").
    // Folded, every word of the artist must be there, so "jay" alone does not stand for "JAY-Z". The
    // artist folder can also vouch for the artist, but only by naming all of it: a "Title - Subtitle"
    // filename leaves the folder out of the path query, and a bucket folder ("Music") must not stand
    // for "Roxy Music".
    private static bool PathNamesTheMatch(SongSearchText.Resolved source, EnrichmentProviderResult match)
    {
        var path = source.PathQuery;
        return (!source.TitleFromPath
                || CandidateTextMatch.AllPresent(match.Title, path)
                || CandidateTextMatch.AllPresent(FoldDashes(match.Title), FoldDashes(path)))
            && (!source.ArtistFromPath
                || CandidateTextMatch.Containment(match.Artist, path) > 0
                || CandidateTextMatch.AllPresent(FoldDashes(match.Artist), FoldDashes(path))
                || CandidateTextMatch.AllPresent(match.Artist, source.Artist)
                || CandidateTextMatch.AllPresent(FoldDashes(match.Artist), FoldDashes(source.Artist)));
    }

    private static string? FoldDashes(string? value) => value is null ? null : Dash().Replace(value, " ");

    [GeneratedRegex("[-\u2010-\u2015\u2212]")]
    private static partial Regex Dash();

    /// <summary>
    /// Tier 4 — no tier above reached a verdict. Once every provider has had its turn the song needs
    /// review, surfacing the highest-confidence candidate so the review UI / bulk-approve can find it;
    /// until then it stays <see cref="EnrichmentStatus.Pending"/> so a not-yet-answered provider can
    /// still corroborate.
    /// </summary>
    private static ConsensusResult FinalizeReviewOrPending(List<Candidate> candidates, bool allAttempted)
    {
        if (!allAttempted)
            return new ConsensusResult(EnrichmentStatus.Pending, null, 0, []);

        var reviewWinner = candidates.OrderByDescending(c => c.Confidence).First();
        return new ConsensusResult(
            EnrichmentStatus.NeedsReview, reviewWinner.Result, reviewWinner.Confidence,
            [reviewWinner.Provider]);
    }

    /// <summary>
    /// Returns a winning <see cref="ConsensusResult"/> when the community tracker confidently
    /// matched (recommended <see cref="EnrichmentStatus.Matched"/> at or above the corroboration
    /// floor), or null when it didn't. The tracker only produces a candidate for the artists it
    /// covers, so this is the "prefer the tracker for those songs" rule.
    /// </summary>
    private static ConsensusResult? TryTrackerPreference(
        List<SongProviderAttempt> attempts,
        IReadOnlySet<EnrichmentProvider> enabledProviders,
        double corroborationFloor)
    {
        // Community trackers are single-artist catalogs gated by disjoint allowlists, so at most
        // one of them has a matched attempt for any given song. Prefer whichever fired.
        foreach (var trackerProvider in TrackerProviders)
        {
            if (!enabledProviders.Contains(trackerProvider))
                continue;

            var attempt = attempts.FirstOrDefault(a =>
                a.Provider == trackerProvider
                && a.Status == ProviderAttemptStatus.Matched
                && a.MatchedDataJson is not null);
            if (attempt is null)
                continue;

            var result = TryDeserialize(attempt.MatchedDataJson!);
            if (result is null
                || result.RecommendedStatus != EnrichmentStatus.Matched
                || result.MatchConfidence < corroborationFloor)
                continue;

            return new ConsensusResult(
                EnrichmentStatus.Matched, result, result.MatchConfidence, [trackerProvider]);
        }

        return null;
    }

    internal static List<Candidate>? BuildBestCluster(List<Candidate> strong, IdentityMatchOptions opts)
    {
        if (strong.Count == 0)
            return null;

        var clusters = new List<List<Candidate>>();
        foreach (var candidate in strong)
        {
            var placed = false;
            foreach (var cluster in clusters)
            {
                if (cluster.Any(m => m.Identity.AgreesWith(candidate.Identity, opts)))
                {
                    cluster.Add(candidate);
                    placed = true;
                    break;
                }
            }

            if (!placed)
                clusters.Add([candidate]);
        }

        return clusters
            .OrderByDescending(c => c.Select(x => x.Provider).Distinct().Count())
            .ThenByDescending(c => c.Sum(x => x.Confidence))
            .First();
    }

    /// <summary>
    /// Overlays the corroborated release's album-level fields onto the identity winner. Identity
    /// fields (title, artist, ISRC, IDs) stay with the winner; only the album/release fields are
    /// replaced when the selector produced a value.
    /// </summary>
    private static EnrichmentProviderResult ApplyRelease(EnrichmentProviderResult winner, ReleaseSelector.Selection release)
        => winner with
        {
            Album = release.Album ?? winner.Album,
            Year = release.Year ?? winner.Year,
            TrackNumber = release.TrackNumber ?? winner.TrackNumber,
            DiscNumber = release.DiscNumber ?? winner.DiscNumber,
            TotalDiscs = release.TotalDiscs ?? winner.TotalDiscs,
            TotalTracks = release.TotalTracks ?? winner.TotalTracks,
            ReleaseTypePrimary = release.ReleaseTypePrimary ?? winner.ReleaseTypePrimary,
            ReleaseTypes = release.ReleaseTypes ?? winner.ReleaseTypes,
            IsCompilation = release.IsCompilation ?? winner.IsCompilation,
        };

    /// <summary>
    /// Borrows the discrete per-artist credit (Artists + aligned MusicBrainz artist ids) from an
    /// agreeing cluster member when the identity winner doesn't carry one — e.g. an AcoustID or
    /// Deezer winner corroborated by MusicBrainz. The cluster already agreed on the recording, so
    /// the donor's credit describes the same track; without this, the song keeps a combined
    /// display-credit only and the tag writer can't emit per-artist ARTISTS values.
    /// Artists and ArtistMusicBrainzIds always travel together from the SAME donor (they're
    /// positionally aligned); ids alone are only borrowed when the donor's artist list matches the
    /// winner's, so we never pair one provider's names with another's ids.
    /// </summary>
    private static EnrichmentProviderResult OverlayDiscreteArtists(
        EnrichmentProviderResult winner, List<Candidate> cluster)
    {
        var donors = cluster
            .Where(c => !string.IsNullOrWhiteSpace(c.Result.Artists))
            .OrderBy(c => c.Provider switch
            {
                EnrichmentProvider.MusicBrainzWeb => 0,
                EnrichmentProvider.SpotifyAPI => 1,
                EnrichmentProvider.Deezer => 2,
                _ => 3,
            })
            .Select(c => c.Result)
            .ToList();

        if (string.IsNullOrWhiteSpace(winner.Artists))
        {
            var donor = donors.FirstOrDefault();
            return donor is null
                ? winner
                : winner with { Artists = donor.Artists, ArtistMusicBrainzIds = donor.ArtistMusicBrainzIds };
        }

        if (string.IsNullOrWhiteSpace(winner.ArtistMusicBrainzIds))
        {
            var idDonor = donors.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r.ArtistMusicBrainzIds)
                && SameArtistList(winner.Artists, r.Artists));
            if (idDonor is not null)
                return winner with { ArtistMusicBrainzIds = idDonor.ArtistMusicBrainzIds };
        }

        return winner;
    }

    private static bool SameArtistList(string? a, string? b)
    {
        var left = Metadata.MultiValue.Split(a);
        var right = Metadata.MultiValue.Split(b);
        return left.Length == right.Length
            && left.Zip(right).All(pair => string.Equals(
                TitleNormalizer.NormalizeForSearch(pair.First),
                TitleNormalizer.NormalizeForSearch(pair.Second),
                StringComparison.Ordinal));
    }

    /// <summary>
    /// True when a cluster corroborates its identity strongly enough that a lone duration_mismatch is
    /// padding (a download-origin file's audio came from a different source than the canonical master)
    /// rather than a wrong match: either AcoustID is in the cluster — the file's own fingerprint
    /// resolved to this recording — or ≥2 distinct providers independently carry the same ISRC.
    /// </summary>
    private static bool HasStrongDurationCorroboration(List<Candidate> cluster)
    {
        if (cluster.Any(c => c.Provider == EnrichmentProvider.AcoustID))
            return true;

        return cluster
            .Where(c => !string.IsNullOrWhiteSpace(c.Identity.Isrc))
            .GroupBy(c => ProviderIdentity.NormalizeIsrc(c.Identity.Isrc))
            .Any(g => g.Select(c => c.Provider).Distinct().Count() >= 2);
    }

    internal static double CombineConfidence(IEnumerable<Candidate> cluster)
    {
        var inverse = 1.0;
        foreach (var c in cluster)
            inverse *= 1.0 - Math.Clamp(c.Confidence, 0, 1);
        return Math.Min(0.99, 1.0 - inverse);
    }

    /// <summary>Community trackers, in preference order, that win outright on a confident match.</summary>
    private static readonly EnrichmentProvider[] TrackerProviders =
        [EnrichmentProvider.Tracker, EnrichmentProvider.YeTracker];

    public static bool IsNameBased(EnrichmentProvider provider)
        => provider is EnrichmentProvider.SpotifyAPI
            or EnrichmentProvider.MusicBrainzWeb
            or EnrichmentProvider.Deezer
            or EnrichmentProvider.AppleMusic;

    private static ProviderIdentity ToIdentity(EnrichmentProviderResult r)
        => new(
            r.Artist,
            r.Title,
            r.Album,
            r.DurationSeconds,
            r.Isrc,
            r.MusicBrainzId,
            r.SpotifyId,
            VersionQualifier.Detect(r.Title, r.Album));

    internal static EnrichmentProviderResult? TryDeserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<EnrichmentProviderResult>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
