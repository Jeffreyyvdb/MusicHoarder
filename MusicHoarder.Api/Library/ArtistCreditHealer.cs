using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>A matched song missing its discrete artist credit, with the credit a heal would apply.</summary>
public sealed record ArtistCreditGap(
    int SongId,
    string? Artist,
    string? Title,
    EnrichmentProvider DonorProvider,
    string Artists,
    string? ArtistMusicBrainzIds);

/// <summary>Outcome of a self-heal pass.</summary>
public sealed record ArtistCreditHealResult(int SongsHealed, int SongsRequeued);

public interface IArtistCreditHealer
{
    /// <summary>Dry-run detection: every healable song with the credit that would be applied. Read-only.</summary>
    Task<IReadOnlyList<ArtistCreditGap>> DetectAsync(CancellationToken ct = default);

    /// <summary>
    /// Backfills <see cref="SongMetadata.Artists"/> (and aligned <see cref="SongMetadata.ArtistMusicBrainzIds"/>)
    /// for matched songs that predate discrete-artist enrichment, from the matched MusicBrainz/Spotify
    /// attempt already stored in <see cref="SongProviderAttempt.MatchedDataJson"/> — no provider calls.
    /// Without the discrete list the tag writer can't emit per-artist ARTISTS frames, so the combined
    /// display credit becomes one merged "artist" in Navidrome. Already-built rows are re-queued for an
    /// in-place re-tag. Idempotent — healed rows leave the eligibility predicate (Artists is set), so a
    /// second pass finds nothing; no marker columns. Never bumps EnrichedAtUtc (no grade staleness).
    /// </summary>
    Task<ArtistCreditHealResult> HealAsync(CancellationToken ct = default);
}

public sealed class ArtistCreditHealer(
    MusicHoarderDbContext db,
    ILogger<ArtistCreditHealer> logger) : IArtistCreditHealer
{
    private sealed record CandidateAttempt(
        EnrichmentProvider Provider,
        DateTime AttemptedAtUtc,
        string MatchedDataJson);

    private sealed record EligibleCandidate(
        int Id,
        string? Artist,
        string? Title,
        string? MusicBrainzId,
        string? SpotifyId,
        List<CandidateAttempt> Attempts);

    public async Task<IReadOnlyList<ArtistCreditGap>> DetectAsync(CancellationToken ct = default)
    {
        var candidates = await QueryEligibleCandidatesAsync(ct);

        var report = new List<ArtistCreditGap>();
        foreach (var candidate in candidates)
        {
            var donor = PickDonor(candidate);
            if (donor is null)
                continue;

            report.Add(new ArtistCreditGap(
                candidate.Id, candidate.Artist, candidate.Title,
                donor.Value.Provider, donor.Value.Artists, donor.Value.ArtistMusicBrainzIds));
        }

        return report.OrderBy(g => g.SongId).ToList();
    }

    public async Task<ArtistCreditHealResult> HealAsync(CancellationToken ct = default)
    {
        // Decide on projected columns first so no-op builds (every remaining un-split song has no
        // matching donor) load zero full SongMetadata rows and leave the change tracker empty.
        var candidates = await QueryEligibleCandidatesAsync(ct);
        var donorsBySongId = new Dictionary<int, (EnrichmentProvider Provider, string Artists, string? ArtistMusicBrainzIds)>();
        foreach (var candidate in candidates)
        {
            if (PickDonor(candidate) is { } donor)
                donorsBySongId[candidate.Id] = donor;
        }

        if (donorsBySongId.Count == 0)
            return new ArtistCreditHealResult(0, 0);

        var songIds = donorsBySongId.Keys.ToList();
        var songs = await db.Songs
            .IgnoreQueryFilters()
            .Where(s => songIds.Contains(s.Id))
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            .ExcludingDemoTenant()
            .Where(s => !s.IsDuplicate)
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
            .Where(s => s.Artists == null || s.Artists == "")
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var healed = 0;
        var requeued = 0;

        foreach (var song in songs)
        {
            if (!donorsBySongId.TryGetValue(song.Id, out var donor))
                continue;

            song.CaptureOriginalMetadata();

            SongChangeAudit.Record(
                db, SongChangeAudit.ArtistCreditHeal, now,
                song.Id, nameof(SongMetadata.Artists), song.Artists, donor.Artists);
            song.Artists = donor.Artists;

            if (donor.ArtistMusicBrainzIds is not null && string.IsNullOrWhiteSpace(song.ArtistMusicBrainzIds))
            {
                SongChangeAudit.Record(
                    db, SongChangeAudit.ArtistCreditHeal, now,
                    song.Id, nameof(SongMetadata.ArtistMusicBrainzIds), song.ArtistMusicBrainzIds,
                    donor.ArtistMusicBrainzIds);
                song.ArtistMusicBrainzIds = donor.ArtistMusicBrainzIds;
            }

            healed++;

            // Re-tag the already-built file so the on-disk ARTISTS frames converge too.
            // RequeueForRetag sets PreviousDestinationPath (the force-rebuild signal — FLAC re-tags
            // are size-identical and would otherwise be skipped) and moves the row off Done, so
            // RebuildOnMetadataChangeInterceptor skips it — no double reset even though tag-relevant
            // columns changed above. Rows not yet Done just build with the credit on their normal turn.
            if (song.LibraryBuildStatus == LibraryBuildStatus.Done)
            {
                song.RequeueForRetag();
                requeued++;
            }
        }

        if (healed > 0)
        {
            var vanished = await SelfHealSave.SaveSkippingVanishedSongsAsync(db, logger, ct);
            healed -= vanished.Songs;
            requeued -= vanished.Requeued;
            logger.LogInformation(
                "Artist-credit self-heal: {Healed} songs backfilled with discrete artists, {Requeued} re-queued for re-tag",
                healed, requeued);
        }

        return new ArtistCreditHealResult(healed, requeued);
    }

    // Matched songs without a discrete credit that have a stored MB/Spotify matched attempt to heal
    // from. Demo rows are excluded for the same reason as AlbumSplitHealer: the read-only demo
    // library is seeded terminal with DestinationPath == SourcePath, and a re-queue would point the
    // builder's delete at the source mount. Healed rows fail the Artists predicate → idempotent.
    private Task<List<EligibleCandidate>> QueryEligibleCandidatesAsync(CancellationToken ct) => db.Songs
        .IgnoreQueryFilters()
        .AsNoTracking()
        .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
        .ExcludingDemoTenant()
        .Where(s => !s.IsDuplicate)
        .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched)
        .Where(s => s.Artists == null || s.Artists == "")
        .Where(s => s.ProviderAttempts.Any(a =>
            (a.Provider == EnrichmentProvider.MusicBrainzWeb || a.Provider == EnrichmentProvider.SpotifyAPI)
            && a.Status == ProviderAttemptStatus.Matched
            && a.MatchedDataJson != null))
        .Select(s => new EligibleCandidate(
            s.Id,
            s.Artist,
            s.Title,
            s.MusicBrainzId,
            s.SpotifyId,
            s.ProviderAttempts
                .Where(a => (a.Provider == EnrichmentProvider.MusicBrainzWeb || a.Provider == EnrichmentProvider.SpotifyAPI)
                    && a.Status == ProviderAttemptStatus.Matched
                    && a.MatchedDataJson != null)
                .Select(a => new CandidateAttempt(a.Provider, a.AttemptedAtUtc, a.MatchedDataJson!))
                .ToList()))
        .ToListAsync(ct);

    /// <summary>
    /// The stored attempt to heal from: MusicBrainz preferred over Spotify (it carries aligned
    /// artist MBIDs), and only an attempt that matched the SAME recording the song ended up with —
    /// a stale attempt for a different match must never donate its credit.
    /// </summary>
    private static (EnrichmentProvider Provider, string Artists, string? ArtistMusicBrainzIds)? PickDonor(
        EligibleCandidate song)
    {
        foreach (var provider in (ReadOnlySpan<EnrichmentProvider>)
                 [EnrichmentProvider.MusicBrainzWeb, EnrichmentProvider.SpotifyAPI])
        {
            var attempt = song.Attempts
                .Where(a => a.Provider == provider)
                .OrderByDescending(a => a.AttemptedAtUtc)
                .FirstOrDefault();
            if (attempt is null)
                continue;

            var candidate = ConsensusEvaluator.TryDeserialize(attempt.MatchedDataJson);
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.Artists))
                continue;

            var sameIdentity = provider switch
            {
                EnrichmentProvider.MusicBrainzWeb =>
                    !string.IsNullOrWhiteSpace(song.MusicBrainzId)
                    && string.Equals(candidate.MusicBrainzId, song.MusicBrainzId, StringComparison.OrdinalIgnoreCase),
                EnrichmentProvider.SpotifyAPI =>
                    !string.IsNullOrWhiteSpace(song.SpotifyId)
                    && string.Equals(candidate.SpotifyId, song.SpotifyId, StringComparison.Ordinal),
                _ => false,
            };
            if (!sameIdentity)
                continue;

            // Ids only when positionally aligned with the artist list — a misaligned pair is worse
            // than names alone.
            var artists = MultiValue.Split(candidate.Artists);
            var ids = MultiValue.Split(candidate.ArtistMusicBrainzIds);
            var alignedIds = ids.Length > 0 && ids.Length == artists.Length
                ? candidate.ArtistMusicBrainzIds
                : null;

            return (provider, candidate.Artists!, alignedIds);
        }

        return null;
    }
}
