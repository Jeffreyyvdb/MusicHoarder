using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Enrichment;

/// <summary>
/// Runs <see cref="StoredGenreCleanup"/> when the API starts and once more after <see cref="SecondPassDelay"/>.
/// During a rolling deploy the previous version still runs beside this one and can save the old labels again;
/// the second pass also takes the songs that were being built during the first.
/// </summary>
public sealed class StoredGenreCleanupBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<MusicEnricherOptions> options,
    ILogger<StoredGenreCleanupBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan SecondPassDelay = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunPassAsync(stoppingToken);
            await Task.Delay(SecondPassDelay, stoppingToken);
            await RunPassAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunPassAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var result = await StoredGenreCleanup.RunAsync(
                scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>(),
                LyricsProbeShiftRepair.RetagsBuiltFiles(options.CurrentValue),
                ct);
            if (result.RemovedLabels.Count > 0)
                logger.LogInformation(
                    "Removed {LabelCount} labels that are no genre from {Songs} songs, {Plays} plays and {Skips} skips: {Labels}",
                    result.RemovedLabels.Count, result.Songs, result.Plays, result.Skips, string.Join("; ", result.RemovedLabels));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Cleaning the stored genres failed");
        }
    }
}
