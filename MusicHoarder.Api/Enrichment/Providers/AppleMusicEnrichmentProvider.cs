using Microsoft.Extensions.Options;
using MusicHoarder.Api.AppleMusic;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment.Providers;

/// <summary>
/// Free, no-auth Apple/iTunes name-based enrichment provider. Search-only (iTunes carries no
/// ISRC), so it acts purely as a corroborating voter. Priority 350 so it runs after the
/// ISRC-bearing providers (Deezer 250 / Spotify 300).
/// <para>
/// A track tagged with an album is first scored against that album's whole iTunes tracklist
/// (<see cref="AppleMusicAlbumIndex"/>, two requests per album, shared by all its tracks); a clean
/// match there needs no request of its own. Anything else — no album, an album iTunes does not
/// carry, a track the album does not hold — falls through to the per-track search, scored together
/// with the album's tracks, so the album can only add candidates.
/// </para>
/// </summary>
public class AppleMusicEnrichmentProvider(
    IAppleMusicCatalogService catalog,
    AppleMusicAlbumIndex albumIndex,
    IOptionsMonitor<MusicEnricherOptions> options,
    ILogger<AppleMusicEnrichmentProvider> logger) : IEnrichmentProvider
{
    public string Name => "AppleMusic";
    public int Priority => 350;

    public bool CanHandle(SongMetadata song) =>
        SongSearchText.HasSearchableText(song, options.CurrentValue.SourceDirectory);

    public async Task<ProviderOutcome> TryEnrichAsync(SongMetadata song, CancellationToken ct = default)
    {
        var resolved = SongSearchText.ResolveDetailed(song, options.CurrentValue.SourceDirectory);
        if (string.IsNullOrWhiteSpace(resolved.Artist) || string.IsNullOrWhiteSpace(resolved.Title))
        {
            logger.LogDebug("Apple Music enrichment: no searchable artist/title (SongId={SongId})", song.Id);
            return new ProviderNoMatch();
        }

        var opts = options.CurrentValue;
        var thresholds = new CatalogMatchResolver.MatchThresholds(opts.AppleMusicApiMinConfidence, opts.AppleMusicApiMatchedThreshold);
        IReadOnlyList<AppleMusicCatalogTrack> albumTracks = [];
        IReadOnlyList<AppleMusicCatalogTrack> searched;
        try
        {
            albumTracks = await AlbumTracksAsync(song, resolved, ct);
            var fromAlbum = CatalogMatchResolver.SelectBest(
                albumTracks, track => ScoreCandidate(song, resolved, track, opts));
            if (fromAlbum is not null && CatalogMatchResolver.IsAutomaticMatch(fromAlbum.Score, fromAlbum.Warnings, thresholds))
            {
                logger.LogDebug("Apple Music matched SongId={SongId} on its album's tracklist", song.Id);
                return Finalize(song, fromAlbum, thresholds);
            }

            searched = await CatalogSearchPlanner.SearchAsync(
                resolved, (query, token) => catalog.SearchTracksAsync(query, token), ct);
        }
        catch (ProviderRateLimitedException ex)
        {
            logger.LogWarning("Apple Music rate limited for song {SongId}, retry after {Delay}s",
                song.Id, ex.RetryAfter.TotalSeconds);
            return new ProviderRateLimited(ex.RetryAfter);
        }

        if (albumTracks.Count == 0 && searched.Count == 0)
        {
            logger.LogDebug("Apple Music search returned no tracks for SongId={SongId}", song.Id);
            return new ProviderNoMatch();
        }

        var best = CatalogMatchResolver.SelectBest(
            albumTracks.Concat(searched), track => ScoreCandidate(song, resolved, track, opts));
        return best is null ? new ProviderNoMatch() : Finalize(song, best, thresholds);
    }

    /// <summary>The tracklist of the album the song is tagged with, when iTunes carries it.</summary>
    private Task<IReadOnlyList<AppleMusicCatalogTrack>> AlbumTracksAsync(
        SongMetadata song, SongSearchText.Resolved resolved, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(resolved.Album))
            return Task.FromResult<IReadOnlyList<AppleMusicCatalogTrack>>([]);

        // The album's own artist when tagged: a featured credit on the track ("A feat. B") would
        // otherwise make every track of the album a different search.
        var artist = string.IsNullOrWhiteSpace(song.AlbumArtist) ? resolved.Artist : song.AlbumArtist.Trim();
        return albumIndex.GetTracksAsync(artist, resolved.Album, ct);
    }

    private ProviderOutcome Finalize(
        SongMetadata song,
        CatalogMatchResolver.ScoredCandidate<AppleMusicCatalogTrack> best,
        CatalogMatchResolver.MatchThresholds thresholds)
        => CatalogMatchResolver.Finalize(
            best.Score,
            best.Warnings,
            thresholds,
            status => BuildResult(song, best.Candidate, best.Score, best.Warnings, status));

    private EnrichmentProviderResult BuildResult(
        SongMetadata song,
        AppleMusicCatalogTrack track,
        double score,
        List<string> warnings,
        EnrichmentStatus status)
    {
        var (effectiveArtist, albumArtist) = CatalogResultArtists.Resolve(song, track.Artist);

        return new EnrichmentProviderResult(
            Artist: effectiveArtist,
            AlbumArtist: albumArtist,
            Title: string.IsNullOrWhiteSpace(track.Title) ? song.Title : track.Title,
            Year: track.ReleaseYear,
            TrackNumber: track.TrackNumber,
            MusicBrainzId: null,
            MusicBrainzReleaseId: null,
            SpotifyId: null,
            AcoustIdTrackId: null,
            Isrc: null,
            MatchedBy: Name,
            MatchConfidence: Math.Clamp(score, 0, 1),
            MatchWarnings: warnings,
            RecommendedStatus: status,
            Album: string.IsNullOrWhiteSpace(track.AlbumName) ? null : track.AlbumName,
            DurationSeconds: track.DurationMs > 0 ? track.DurationMs / 1000 : null);
    }

    // iTunes carries no ISRC, so Apple Music omits the ISRC step (Isrc tuning left null) and otherwise
    // mirrors the shared scoring pipeline with the same penalties as Spotify/Deezer.
    private static (double Score, List<string> Warnings) ScoreCandidate(
        SongMetadata song,
        SongSearchText.Resolved source,
        AppleMusicCatalogTrack track,
        MusicEnricherOptions opts)
        => CatalogCandidateScorer.Score(
            song,
            source,
            new CatalogCandidateScorer.CatalogCandidate(
                track.Artist, track.Title, track.AlbumName, Isrc: null, track.DurationMs, track.TrackNumber),
            new CatalogCandidateScorer.ScoringTuning(
                DurationDeltaThresholdSeconds: opts.AppleMusicApiDurationDeltaThresholdSeconds,
                DurationMismatchPenalty: 0.7,
                VersionMismatchPenalty: 0.6,
                AlbumAgreementConfidenceBoost: opts.AlbumAgreementConfidenceBoost,
                Isrc: null));
}
