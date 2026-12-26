using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality.Jev;

namespace MusicHoarder.Api.Quality;

public sealed class AlbumGradingService(
    IServiceScopeFactory scopeFactory,
    IChatCompletionClient chatClient,
    IAlbumGradingDossierFactory dossierFactory,
    IOwnerLookupService ownerLookup,
    IOptions<MusicEnricherOptions> enricherOptions,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger<AlbumGradingService> logger,
    IGraderTrialRecorder? trialRecorder = null) : IAlbumGradingService
{
    public async Task<GradeAlbumResult> GradeAlbumAsync(int canonicalAlbumId, bool force = false, CancellationToken ct = default)
    {
        var opts = options.CurrentValue;
        var owner = ownerLookup.OwnerUserId;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var album = await db.CanonicalAlbums
            .Include(a => a.Tracks)
            .FirstOrDefaultAsync(a => a.Id == canonicalAlbumId, ct);

        // Only a fetched (linked) album can be graded — there's nothing to judge otherwise.
        if (album is null || album.Status != CanonicalAlbumStatus.Fetched)
            return new GradeAlbumResult(GradeOutcome.NotFound, null);

        var ownedSongs = await LoadOwnedSongsAsync(db, owner, album, ct);
        var latestVerdicts = await LoadLatestSongVerdictsAsync(db, ownedSongs, ct);

        var dossier = dossierFactory.Build(album, ownedSongs, latestVerdicts, enricherOptions.Value.IdentityTitleThreshold);

        return await GradingPipeline.ExecuteAsync(
            db,
            chatClient,
            opts,
            logger,
            trialRecorder,
            GraderSubjectKind.Album,
            album.Id,
            owner,
            AlbumGradingPrompt.Version,
            dossier,
            force,
            loadLatestAsync: token => db.CanonicalAlbumQualityGrades
                .IgnoreQueryFilters()
                .Where(g => g.CanonicalAlbumId == canonicalAlbumId && g.OwnerUserId == owner)
                .OrderByDescending(g => g.GradedAtUtc)
                .FirstOrDefaultAsync(token),
            inspectLatest: g => new GradingPipeline.ExistingGradeInfo(
                g.IsBlank(), g.InputFingerprint, g.Model, g.PromptVersion),
            buildMessages: () => AlbumGradingPrompt.BuildMessages(dossier),
            createGrade: v => new CanonicalAlbumQualityGrade
            {
                CanonicalAlbumId = album.Id,
                OwnerUserId = owner,
                Score = v.Parsed.Score,
                Verdict = v.Parsed.Verdict,
                Summary = v.Parsed.Summary,
                IssuesJson = v.IssuesJson,
                Model = opts.Model,
                PromptVersion = AlbumGradingPrompt.Version,
                InputFingerprint = v.InputFingerprint,
                OwnedTrackCount = ownedSongs.Count,
                CanonicalTrackCount = album.Tracks.Count,
                DurationMs = v.DurationMs,
                RawResponseJson = v.RawResponseJson,
                GradedAtUtc = v.GradedAtUtc,
            },
            createResult: (outcome, grade, error, errorCode) => new GradeAlbumResult(outcome, grade, error, errorCode),
            ct);
    }

    public async Task<AlbumGradingDossier?> BuildDossierAsync(int canonicalAlbumId, CancellationToken ct = default)
    {
        var owner = ownerLookup.OwnerUserId;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var album = await db.CanonicalAlbums
            .AsNoTracking()
            .Include(a => a.Tracks)
            .FirstOrDefaultAsync(a => a.Id == canonicalAlbumId, ct);
        if (album is null || album.Status != CanonicalAlbumStatus.Fetched)
            return null;

        var ownedSongs = await LoadOwnedSongsAsync(db, owner, album, ct);
        var latestVerdicts = await LoadLatestSongVerdictsAsync(db, ownedSongs, ct);
        return dossierFactory.Build(album, ownedSongs, latestVerdicts, enricherOptions.Value.IdentityTitleThreshold);
    }

    /// <summary>The owner's Matched songs whose normalized (albumArtist??artist, album) identity is this album.</summary>
    private static Task<List<OwnedSongForGrading>> LoadOwnedSongsAsync(
        MusicHoarderDbContext db, Guid owner, CanonicalAlbum album, CancellationToken ct) =>
        QueryOwnedSongs(db, owner, album).ToListAsync(ct);

    internal static IQueryable<OwnedSongForGrading> QueryOwnedSongs(
        MusicHoarderDbContext db, Guid owner, CanonicalAlbum album) =>
        db.Songs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == owner && s.DeletedAtUtc == null && !s.IsSynthetic
                && s.EnrichmentStatus == EnrichmentStatus.Matched
                && s.Album != null && s.Album != ""
                && s.NormalizedArtistKey == album.ArtistKey
                && s.NormalizedAlbumKey == album.AlbumKey)
            // The grade's fingerprint covers this list in order.
            .OrderBy(s => s.DiscNumber).ThenBy(s => s.TrackNumber).ThenBy(s => s.Id)
            .Select(s => new OwnedSongForGrading(
                s.Id, s.Title, s.Artist, s.DiscNumber, s.TrackNumber, s.DurationSeconds, s.MusicBrainzId));

    private static async Task<Dictionary<int, SongQualityVerdict>> LoadLatestSongVerdictsAsync(
        MusicHoarderDbContext db, List<OwnedSongForGrading> ownedSongs, CancellationToken ct)
    {
        if (ownedSongs.Count == 0)
            return [];

        var ownedIds = ownedSongs.Select(o => o.Id).ToList();
        var grades = await db.SongQualityGrades
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(g => ownedIds.Contains(g.SongId))
            .Select(g => new { g.SongId, g.Verdict, g.GradedAtUtc })
            .ToListAsync(ct);

        return grades
            .GroupBy(g => g.SongId)
            .ToDictionary(grp => grp.Key, grp => grp.OrderByDescending(x => x.GradedAtUtc).First().Verdict);
    }
}
