using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// Shared base class for periodic Spotify background services that wait for a startup delay,
/// check whether Spotify is connected, run a scoped operation on a fixed interval, and handle
/// disconnection, rate limits, cancellation, and unexpected failures consistently.
/// </summary>
public abstract class SpotifyPeriodicBackgroundService(
    IServiceScopeFactory scopeFactory,
    ILogger logger) : BackgroundService
{
    protected ILogger Logger => logger;

    protected abstract TimeSpan StartupDelay { get; }

    protected abstract string RateLimitLogMessage { get; }

    protected abstract string FailureLogMessage { get; }

    protected abstract bool TryGetPeriod(out TimeSpan period);

    protected abstract Task ExecuteScopedAsync(IServiceProvider services, CancellationToken ct);

    protected virtual Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!TryGetPeriod(out var period))
            return;

        try
        {
            await DelayAsync(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                if (!await IsSpotifyConnectedAsync(scope, stoppingToken))
                {
                    await DelayAsync(period, stoppingToken);
                    continue;
                }

                await ExecuteScopedAsync(scope.ServiceProvider, stoppingToken);
            }
            // An HTTP timeout is also an OperationCanceledException; only a shutdown ends the loop.
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (SpotifyNotConnectedException)
            {
                // disconnected during run
            }
            catch (SpotifyRateLimitException ex)
            {
                Logger.LogWarning(ex, "{Message}", RateLimitLogMessage);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "{Message}", FailureLogMessage);
            }

            try
            {
                await DelayAsync(period, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<bool> IsSpotifyConnectedAsync(IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        // IgnoreQueryFilters: in a hosted-service scope the multi-tenant filter resolves to
        // OwnerUserId == Guid.Empty (no HTTP user) and would hide the owner's settings row.
        return await db.SpotifySettings
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(s => !string.IsNullOrEmpty(s.AccessToken) && !string.IsNullOrEmpty(s.RefreshToken), ct);
    }
}
