using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// The single source of truth for "which songs should the library builder act on". Both the builder's
/// batch query (<see cref="LibraryBuilderService"/>) and the pending-work poll
/// (<see cref="LibraryBuilderBackgroundService"/>) compose it, so they can never diverge — a divergence
/// would make the poll see work the batch query skips and busy-loop.
/// </summary>
public static class LibraryBuildQuery
{
    /// <summary>
    /// How long another account's song waits in hosted storage for its enrichment to end before it is
    /// built with the tags it has. Enrichment can stay Pending for good: with every provider off the
    /// orchestrator skips the song, and a song nothing can search is never picked up. One song's
    /// enrichment usually ends within minutes, and a throttled provider holds a song for
    /// <c>RateLimitDeferralMinutes</c> (30 by default) before consensus goes on without it. A long
    /// backlog can outlast the wait, and its songs then show their download tags until enrichment
    /// reaches them. A song built early is still enriched, and the app shows the tags enrichment writes
    /// later: hosted storage writes none into the file.
    /// </summary>
    public static readonly TimeSpan OtherAccountsEnrichmentWait = TimeSpan.FromHours(1);

    /// <summary>
    /// Real (non-synthetic, non-deleted, non-duplicate) Matched tracks the builder should process:
    /// anything not yet <see cref="LibraryBuildStatus.Done"/>, plus Done rows flagged for a forced
    /// re-tag/relocate (a non-null <see cref="SongMetadata.PreviousDestinationPath"/> or a missing
    /// destination). When <paramref name="lyricsWaitCutoff"/> is non-null, a *fresh* build additionally
    /// waits for its lyrics fetch to resolve before tagging — enrichment commits <c>Matched</c> before the
    /// LRCLIB fetch returns, so without the wait the file is tagged with no lyrics. The wait is bounded by
    /// <see cref="SongMetadata.EnrichedAtUtc"/> against the cutoff so a track whose lyrics never arrive
    /// (e.g. a manual approval, which doesn't fetch lyrics) still builds; forced re-tags and tracks that
    /// can't be searched (no title/artist) never wait. When <paramref name="upgradeRequests"/> is given,
    /// the transient provisional row a quality upgrade's download is scanned as (its
    /// <see cref="SongMetadata.SourcePath"/> is an <see cref="UpgradeRequestStatus.AwaitingIngest"/>
    /// request's <see cref="UpgradeRequest.DownloadedFilePath"/>) is held out of the build entirely.
    /// </summary>
    /// <param name="hostedStorage">
    /// In hosted storage a Done row with an asset is built though it has no destination copy, so only a
    /// Done row with neither is picked up again. Otherwise the build copies into the destination tree,
    /// which belongs to the library owner, so it takes only their rows. In hosted storage another
    /// account's row is built as soon as its enrichment has ended, whatever the outcome, or once it has
    /// waited <see cref="OtherAccountsEnrichmentWait"/> since its file was indexed: nothing is tagged or
    /// copied, its file already carries what was asked for, and that account has no review queue to
    /// release it from, nor any view of a song still Pending.
    /// </param>
    public static IQueryable<SongMetadata> BuildCandidates(
        IQueryable<SongMetadata> songs, DateTime? lyricsWaitCutoff, int maxBuildAttempts,
        bool buildNeedsReview = false, IQueryable<UpgradeRequest>? upgradeRequests = null,
        bool hostedStorage = false)
    {
        var enrichmentWaitCutoff = DateTime.UtcNow - OtherAccountsEnrichmentWait;
        var query = songs
            .Where(s => s.DeletedAtUtc == null && !s.IsSynthetic)
            // Demo songs stream straight off their read-only mount (DestinationPath == SourcePath);
            // building one would copy it into the owner's library and try to prune the mount path.
            .ExcludingDemoTenant()
            .Where(s => !s.IsDuplicate)
            // Normally only strict Matched tracks build. With MusicEnricher:EnableBuildNeedsReview on,
            // uncertain NeedsReview tracks build too (flagged GROUPING="Needs Review" by the tag writer)
            // so they still appear in the library; approving one later re-tags it and clears the flag.
            .Where(s => s.EnrichmentStatus == EnrichmentStatus.Matched
                || (buildNeedsReview && s.EnrichmentStatus == EnrichmentStatus.NeedsReview)
                || (hostedStorage && s.OwnerUserId != WellKnownUsers.OwnerId
                    && (s.EnrichmentStatus != EnrichmentStatus.Pending || s.IndexedAtUtc < enrichmentWaitCutoff)))
            // Branch on hostedStorage in C# rather than capturing it in the expression tree so EF emits a
            // parameter-free predicate that PostgreSQL can prove matches IX_Songs_PendingBuild.
            ;
        query = hostedStorage
            ? query.Where(s => s.LibraryBuildStatus != LibraryBuildStatus.Done
                || (s.DestinationPath == null && s.AudioAssetId == null)
                || s.PreviousDestinationPath != null)
            : query.Where(s => s.LibraryBuildStatus != LibraryBuildStatus.Done
                || s.DestinationPath == null
                || s.PreviousDestinationPath != null);

        query = query
            // Quarantine a track that's failed too many times so a persistently un-writable file can't
            // loop the builder forever (issue #239). Only Failed rows carry a non-zero counter; success
            // and any reset/requeue zero it, so a manual re-build always gets another run.
            .Where(s => s.LibraryBuildStatus != LibraryBuildStatus.Failed
                || s.LibraryBuildAttempts < maxBuildAttempts);

        if (!hostedStorage)
            query = query.OnlyLibraryOwner();

        if (lyricsWaitCutoff is { } cutoff)
        {
            query = query.Where(s =>
                s.LyricsStatus != LyricsStatus.NotFetched   // lyrics resolved (Fetched/Instrumental/NotFound/Failed)
                || s.PreviousDestinationPath != null        // forced re-tag — never wait
                || string.IsNullOrEmpty(s.Title)            // can't fetch lyrics anyway
                || string.IsNullOrEmpty(s.Artist)
                || s.EnrichedAtUtc == null                  // no match timestamp — don't hold
                || s.EnrichedAtUtc < cutoff);               // waited long enough; build with whatever lyrics exist
        }

        if (upgradeRequests is not null)
        {
            // A quality upgrade's download exists only for the merge sweep to verify against real file
            // facts; it is never a library track in its own right. Built anyway, it resolves to the same
            // destination as the recording it duplicates — often the exact path another live row already
            // holds (an .opus target's FLAC sibling) — wins that file on quality, and its hard-delete on
            // merge or abort then leaves that row pointing at nothing. Nothing is lost by waiting: a merge
            // hands the file to the target row, an abort removes the provisional.
            query = query.ExcludingUpgradeProvisionals(upgradeRequests);
        }

        return query;
    }

    /// <summary>
    /// The cutoff a fresh build's <see cref="SongMetadata.EnrichedAtUtc"/> must predate to skip the lyrics
    /// wait, or null when the gate is disabled (<see cref="MusicEnricherOptions.LyricsBeforeBuildWaitMinutes"/> == 0).
    /// The wait exists to embed lyrics in the file, so hosted storage, which writes no tags, never waits.
    /// </summary>
    public static DateTime? LyricsWaitCutoff(MusicEnricherOptions options)
        => options.LyricsBeforeBuildWaitMinutes > 0 && options.StorageMode != StorageMode.Hosted
            ? DateTime.UtcNow - TimeSpan.FromMinutes(options.LyricsBeforeBuildWaitMinutes)
            : null;
}
