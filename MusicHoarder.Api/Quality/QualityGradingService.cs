using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Quality.Jev;

namespace MusicHoarder.Api.Quality;

public class QualityGradingService(
    IServiceScopeFactory scopeFactory,
    IChatCompletionClient chatClient,
    IQualityDossierFactory dossierFactory,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger<QualityGradingService> logger,
    IGraderTrialRecorder? trialRecorder = null) : IQualityGradingService
{
    public async Task<GradeSongResult> GradeSongAsync(int songId, bool force = false, CancellationToken ct = default)
    {
        var opts = options.CurrentValue;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var loaded = await LoadDossierAsync(db, dossierFactory, songId, ct);
        if (loaded is null || !LibraryOwner.Owns(loaded.Value.Song.OwnerUserId))
            return new GradeSongResult(GradeOutcome.NotFound, null);
        var (song, dossier) = loaded.Value;

        return await GradingPipeline.ExecuteAsync(
            db,
            chatClient,
            opts,
            logger,
            trialRecorder,
            GraderSubjectKind.Song,
            song.Id,
            song.OwnerUserId,
            QualityGradingPrompt.Version,
            dossier,
            force,
            loadLatestAsync: token => db.SongQualityGrades
                .IgnoreQueryFilters()
                .Where(g => g.SongId == songId)
                .OrderByDescending(g => g.GradedAtUtc)
                .FirstOrDefaultAsync(token),
            inspectLatest: g => new GradingPipeline.ExistingGradeInfo(
                g.IsBlank(), g.InputFingerprint, g.Model, g.PromptVersion),
            buildMessages: () => QualityGradingPrompt.BuildMessages(dossier),
            createGrade: v => new SongQualityGrade
            {
                SongId = song.Id,
                OwnerUserId = song.OwnerUserId,
                Score = v.Parsed.Score,
                Verdict = v.Parsed.Verdict,
                Summary = v.Parsed.Summary,
                IssuesJson = v.IssuesJson,
                Model = opts.Model,
                PromptVersion = QualityGradingPrompt.Version,
                InputFingerprint = v.InputFingerprint,
                EnrichmentStatusAtGrade = song.EnrichmentStatus.ToString(),
                DestinationPathPreview = dossier.DestinationPathPreview,
                DurationMs = v.DurationMs,
                RawResponseJson = v.RawResponseJson,
                GradedAtUtc = v.GradedAtUtc,
            },
            createResult: (outcome, grade, error, errorCode) => new GradeSongResult(outcome, grade, error, errorCode),
            ct);
    }

    /// <summary>
    /// Loads a live song with what its dossier needs and builds the dossier — the one way to build
    /// it, so the grader trial hashes exactly what the grade hashed. Null when the song is gone.
    /// </summary>
    internal static async Task<(SongMetadata Song, SongGradingDossier Dossier)?> LoadDossierAsync(
        MusicHoarderDbContext db, IQualityDossierFactory dossierFactory, int songId, CancellationToken ct)
    {
        var song = await db.Songs
            .IgnoreQueryFilters()
            .OnlyLibraryOwner()
            .Include(s => s.ProviderAttempts)
            .FirstOrDefaultAsync(s => s.Id == songId && s.DeletedAtUtc == null, ct);
        if (song is null)
            return null;

        var changes = await db.SongMetadataChanges
            .IgnoreQueryFilters()
            .Where(c => c.SongId == songId)
            .ToListAsync(ct);

        return (song, dossierFactory.Build(song, changes));
    }
}
