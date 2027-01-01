using Microsoft.Extensions.Options;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

/// <summary>
/// Periodic sweep that fetches external cover art for already-built album folders still missing a
/// cover on disk — the back-catalog counterpart of the library builder's post-batch cover pass (which
/// only sees freshly built tracks) — and upgrades existing Cover Art Archive covers to Spotify when
/// Spotify covers are enabled and configured. Per-folder retry cooldowns are persisted in
/// <see cref="AlbumCoverFetchAttempt"/> so transient provider failures retry sooner than clean
/// "no provider has it" misses, and restarts don't re-hammer the providers. Folders are processed
/// sequentially: the per-provider rate limiters dominate throughput, and iTunes' backoff window is
/// shared with the enrichment provider, so parallelism would only trip throttles.
/// </summary>
public sealed class ExternalCoverArtSweepBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<MusicEnricherOptions> options,
    ILogger<ExternalCoverArtSweepBackgroundService> logger,
    BackgroundWorkStatus? status = null,
    IProviderRegistry? providerRegistry = null) : BackgroundService
{
    // Let startup work (migrations, demo seeding) settle first.
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (providerRegistry is null && !opts.EnableExternalCoverArtFetch)
        {
            logger.LogInformation("External cover art sweep disabled (EnableExternalCoverArtFetch=false)");
            return;
        }

        logger.LogInformation(
            "External cover art sweep started. Interval={IntervalMinutes}m, BatchSize={BatchSize}",
            opts.ExternalCoverArtSweepIntervalMinutes, opts.ExternalCoverArtSweepBatchSize);

        status?.Idle(BackgroundJobIds.CoverArt, DateTime.UtcNow + InitialDelay);
        if (!await WaitForNextSweepAsync(InitialDelay, stoppingToken))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var observedChange = providerRegistry?.ObserveChanges(ProviderCategory.AlbumCover);
            var interval = TimeSpan.FromMinutes(options.Value.ExternalCoverArtSweepIntervalMinutes);
            try
            {
                if (providerRegistry is not null
                    && !await providerRegistry.HasAnyEnabledAsync(ProviderCategory.AlbumCover, stoppingToken))
                {
                    status?.Idle(BackgroundJobIds.CoverArt, DateTime.UtcNow + interval);
                    if (!await providerRegistry.WaitForChangeOrDelayAsync(ProviderCategory.AlbumCover, interval, stoppingToken, observedChange))
                        break;
                    continue;
                }

                status?.Working(BackgroundJobIds.CoverArt);
                var written = await RunSweepAsync(stoppingToken);
                if (written > 0)
                {
                    logger.LogInformation("External cover art sweep wrote {Count} covers", written);
                }
                status?.Idle(BackgroundJobIds.CoverArt, DateTime.UtcNow + interval, worked: written > 0);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "External cover art sweep failed");
                status?.Failing(BackgroundJobIds.CoverArt, ex, DateTime.UtcNow + interval);
            }

            if (!await WaitForNextSweepAsync(interval, stoppingToken, observedChange))
                break;
        }
    }

    internal async Task<int> RunSweepAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var sweep = new ExternalCoverArtSweep(
            services.GetRequiredService<MusicHoarderDbContext>(),
            services.GetRequiredService<ICoverArtResolver>(),
            services.GetRequiredService<IAlbumCoverWriter>(),
            services.GetRequiredService<System.IO.Abstractions.IFileSystem>(),
            options.Value,
            providerRegistry);
        return await sweep.RunAsync(ct);
    }

    private async Task<bool> WaitForNextSweepAsync(
        TimeSpan delay,
        CancellationToken stoppingToken,
        Task? observedChange = null)
    {
        if (providerRegistry is not null)
        {
            return await providerRegistry.WaitForChangeOrDelayAsync(
                ProviderCategory.AlbumCover, delay, stoppingToken, observedChange);
        }

        try
        {
            await Task.Delay(delay, stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
