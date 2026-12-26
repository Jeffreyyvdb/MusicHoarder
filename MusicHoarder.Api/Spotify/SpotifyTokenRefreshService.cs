using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Spotify;

public class SpotifyTokenRefreshService(
    ISpotifyOAuthService spotifyOAuth,
    IOptions<SpotifyOptions> spotifyOptions,
    SpotifyTokenRefreshHealth health,
    ILogger<SpotifyTokenRefreshService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var checkInterval = TimeSpan.FromSeconds(
            Math.Clamp(spotifyOptions.Value.SpotifyTokenRefreshIntervalSeconds, 15, 180));

        logger.LogInformation("Spotify token refresh service started (interval {Seconds}s)", checkInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await spotifyOAuth.EnsureValidTokenAsync(stoppingToken);
                if (result.Success)
                    health.RecordSuccess();
                else
                    ReportFailure(result.Error ?? "The token was not refreshed.", null);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                ReportFailure(ex.Message, ex);
            }

            try
            {
                await Task.Delay(checkInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        logger.LogInformation("Spotify token refresh service stopped");
    }

    private void ReportFailure(string error, Exception? exception)
    {
        var failures = health.RecordFailure(error);

        // Escalate to Error exactly once, when the streak first crosses the degraded threshold,
        // so a persistent failure surfaces loudly without spamming the log every interval after.
        if (failures == SpotifyTokenRefreshHealthCheck.DegradedThreshold)
            logger.LogError(exception, "Spotify token refresh has failed {Failures} times in a row; downstream Spotify stages will degrade until it recovers. Last error: {Error}", failures, error);
        else
            logger.LogWarning(exception, "Spotify token refresh check failed (failure #{Failures}): {Error}", failures, error);
    }
}
