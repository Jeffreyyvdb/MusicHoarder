using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Quality;

public class QualityGradingService(
    IServiceScopeFactory scopeFactory,
    IChatCompletionClient chatClient,
    IQualityDossierFactory dossierFactory,
    IOptionsMonitor<QualityGradingOptions> options,
    ILogger<QualityGradingService> logger) : IQualityGradingService
{
    public async Task<GradeSongResult> GradeSongAsync(int songId, bool force = false, CancellationToken ct = default)
    {
        var opts = options.CurrentValue;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        var song = await db.Songs
            .IgnoreQueryFilters()
            .OnlyLibraryOwner()
            .Include(s => s.ProviderAttempts)
            .FirstOrDefaultAsync(s => s.Id == songId && s.DeletedAtUtc == null, ct);
        if (song is null)
            return new GradeSongResult(GradeOutcome.NotFound, null);

        var changes = await db.SongMetadataChanges
            .IgnoreQueryFilters()
            .Where(c => c.SongId == songId)
            .ToListAsync(ct);

        var dossier = dossierFactory.Build(song, changes);

        return await GradingPipeline.ExecuteAsync(
            db,
            chatClient,
            opts,
            logger,
            $"song {song.Id}",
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
}
