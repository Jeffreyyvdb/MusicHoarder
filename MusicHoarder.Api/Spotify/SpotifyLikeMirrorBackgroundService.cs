using Microsoft.Extensions.Options;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// What the like endpoints call after a like or unlike of the owner's own song. They never talk to Spotify:
/// the one sweep loop in <see cref="SpotifyLikeMirrorBackgroundService"/> does.
/// </summary>
public interface ISpotifyLikeMirrorTrigger
{
    void Wake(Guid ownerUserId);
}

/// <summary>When the like mirror sweeps, apart from its configured interval.</summary>
/// <param name="StartupDelay">How long after the API starts the first sweep may run.</param>
/// <param name="Debounce">How long a wake waits for another one, so a quick unlike and like make one sweep.</param>
/// <param name="DebounceCap">The longest a burst of wakes can hold a sweep back, however long it lasts.</param>
/// <param name="RateLimitFloor">The shortest pause after Spotify rate limited a sweep.</param>
internal sealed record SpotifyLikeMirrorTiming(
    TimeSpan StartupDelay, TimeSpan Debounce, TimeSpan DebounceCap, TimeSpan RateLimitFloor)
{
    public static SpotifyLikeMirrorTiming Default { get; } = new(
        StartupDelay: TimeSpan.FromMinutes(1),
        Debounce: TimeSpan.FromSeconds(2),
        DebounceCap: TimeSpan.FromSeconds(10),
        RateLimitFloor: TimeSpan.FromMinutes(15));

    /// <summary>How long to wait for the next wake of a burst, or null once the burst has held the sweep back long enough.</summary>
    public TimeSpan? DebounceWait(TimeSpan sinceFirstWake)
    {
        var left = DebounceCap - sinceFirstWake;
        if (left <= TimeSpan.Zero)
            return null;
        return left < Debounce ? left : Debounce;
    }

    /// <summary>How long to leave Spotify alone after a rate limit: what it asked for, and never less than the floor.</summary>
    public TimeSpan RateLimitPause(TimeSpan? retryAfter) =>
        retryAfter is { } asked && asked > RateLimitFloor ? asked : RateLimitFloor;
}

/// <summary>
/// Runs <see cref="SpotifyLikeMirrorReconciler"/> on an interval and shortly after a wake. Sweeps never
/// overlap, wakes that arrive close together coalesce into one sweep, and after a rate limit nothing is
/// sent until Spotify's Retry-After has passed, whatever wakes arrive meanwhile.
/// </summary>
public sealed class SpotifyLikeMirrorBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<SpotifyOptions> options,
    ILogger<SpotifyLikeMirrorBackgroundService> logger,
    TimeProvider? time = null) : BackgroundService, ISpotifyLikeMirrorTrigger
{
    private readonly SemaphoreSlim _wakes = new(0);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    internal SpotifyLikeMirrorTiming Timing { get; init; } = SpotifyLikeMirrorTiming.Default;

    public void Wake(Guid ownerUserId)
    {
        if (LibraryOwner.Owns(ownerUserId))
            _wakes.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timing.StartupDelay, _time, stoppingToken);

            var sweepNow = options.CurrentValue.LikeMirrorIntervalMinutes > 0;
            while (true)
            {
                if (!sweepNow)
                    await WaitForWakeOrIntervalAsync(stoppingToken);
                sweepNow = false;

                // The sweep reads the likes after this point, so it covers every wake so far. One that
                // arrives while it runs stays counted and starts the next sweep.
                while (_wakes.Wait(0, stoppingToken)) { }

                var result = await SweepAsync(stoppingToken);
                if (result.RateLimited)
                {
                    await Task.Delay(Timing.RateLimitPause(result.RetryAfter), _time, stoppingToken);
                    sweepNow = true;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task WaitForWakeOrIntervalAsync(CancellationToken ct)
    {
        var minutes = options.CurrentValue.LikeMirrorIntervalMinutes;
        var interval = minutes > 0 ? TimeSpan.FromMinutes(minutes) : Timeout.InfiniteTimeSpan;
        if (!await WaitForWakeAsync(interval, ct))
            return;

        var firstWake = _time.GetTimestamp();
        while (Timing.DebounceWait(_time.GetElapsedTime(firstWake)) is { } wait && await WaitForWakeAsync(wait, ct)) { }
    }

    private async Task<bool> WaitForWakeAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_wakes.Wait(0, ct))
            return true;

        if (timeout == Timeout.InfiniteTimeSpan)
        {
            await _wakes.WaitAsync(ct);
            return true;
        }

        if (timeout <= TimeSpan.Zero)
            return false;

        using var timeoutCts = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await _wakes.WaitAsync(linked.Token);
            return true;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<SpotifyLikeMirrorSweepResult> SweepAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<SpotifyLikeMirrorReconciler>().ReconcileAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Spotify like mirror sweep failed");
            return default;
        }
    }
}
