using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.BackgroundWork;

/// <summary>
/// The Pipeline page's job rows as OpenTelemetry gauges. They read one snapshot that a collection
/// refreshes in the background at most once per <see cref="MaxAge"/>, so an instance with no OTLP
/// reader (nothing collects) runs no extra queries. The Pipeline page is answered from the same
/// snapshot, through <see cref="ReadForAsync"/>. Tags are the job's wire id and, for the state gauge,
/// the state: never a label, caption or reason, which are free text. The job tag is not named <c>job</c>
/// because Prometheus's OTLP ingestion sets its own <c>job</c> label.
/// </summary>
public sealed class BackgroundWorkMetrics
{
    /// <summary>Meter name; must match the <c>AddMeter</c> registration in ServiceDefaults.</summary>
    public const string MeterName = "MusicHoarder.BackgroundWork";

    public const string JobTag = "background_job";
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromMinutes(2);

    /// <summary>A request that finds the snapshot older than this has it refreshed behind it.</summary>
    internal static readonly TimeSpan RequestRefreshAge = TimeSpan.FromSeconds(20);

    internal sealed record Snapshot(DateTime ReadAtUtc, IReadOnlyList<BackgroundJobRead> Jobs);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _stopping;
    private readonly ILogger<BackgroundWorkMetrics> _logger;
    private volatile Snapshot? _snapshot;
    private int _refreshing;
    private DateTimeOffset? _lastAttempt;

    public BackgroundWorkMetrics(
        IMeterFactory meterFactory,
        IServiceScopeFactory scopes,
        TimeProvider clock,
        IHostApplicationLifetime lifetime,
        ILogger<BackgroundWorkMetrics> logger)
    {
        _scopes = scopes;
        _clock = clock;
        _stopping = lifetime.ApplicationStopping;
        _logger = logger;
        var meter = meterFactory.Create(MeterName);

        meter.CreateObservableGauge("mh.background.job.state", StateMeasurements,
            description: "1 for the state a background job is in and 0 for each other state.");
        meter.CreateObservableGauge("mh.background.job.headline", () => PerJob(j => j.Headline.Value),
            description: "The figure a background job's row leads with.");
        meter.CreateObservableGauge("mh.background.job.headline_of", () => PerJob(j => j.Headline.Of),
            description: "The whole the headline figure is part of, when it is a part.");
        meter.CreateObservableGauge("mh.background.job.done_today", () => PerJob(j => j.Trend.Count == 0 ? null : j.Trend[^1]),
            description: "Work a background job has done so far today (UTC).");
        meter.CreateObservableGauge("mh.background.job.last_worked_timestamp_seconds", () => PerJob(j => UnixSeconds(j.LastWorkedAtUtc)),
            unit: "s", description: "When a background job last did useful work, as Unix time.");
        meter.CreateObservableGauge("mh.background.job.eta_timestamp_seconds", () => PerJob(j => UnixSeconds(j.Headline.EtaUtc)),
            unit: "s", description: "When a background job's backlog runs out at the recent rate, as Unix time.");
    }

    /// <summary>The latest refresh, running or finished. Tests await it.</summary>
    internal Task? Refresh { get; private set; }

    /// <summary>
    /// The job rows for a request by <paramref name="userId"/>, and when they were read. The library
    /// owner gets the snapshot while it is within <see cref="MaxAge"/>; the page polls, so its next
    /// request gets the refresh this one started. The snapshot holds only the owner's rows, so any other
    /// admin reads their own.
    /// </summary>
    internal async Task<Snapshot> ReadForAsync(Guid userId, Func<Task<IReadOnlyList<BackgroundJobRead>>> read)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (userId != WellKnownUsers.OwnerId)
            return new Snapshot(now, await read());

        if (_snapshot is { } held && now - held.ReadAtUtc <= MaxAge)
        {
            if (now - held.ReadAtUtc > RequestRefreshAge)
                StartRefreshIfDue(RequestRefreshAge);
            return held;
        }

        return _snapshot = new Snapshot(now, await read());
    }

    private IReadOnlyList<BackgroundJobRead> Jobs()
    {
        StartRefreshIfDue(MaxAge);
        return _snapshot?.Jobs ?? [];
    }

    private void StartRefreshIfDue(TimeSpan age)
    {
        if (_stopping.IsCancellationRequested || Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
            return;

        // Due from the last attempt, not the last success, so a failing refresh is retried once per
        // that age instead of by every gauge of every collection.
        var now = _clock.GetUtcNow();
        if (_lastAttempt is { } last && now - last <= age)
        {
            Volatile.Write(ref _refreshing, 0);
            return;
        }

        _lastAttempt = now;
        // The refresh must not inherit a caller's HttpContext, or a request's user would win over ActAs.
        using (ExecutionContext.SuppressFlow())
            Refresh = Task.Run(RefreshAsync);
    }

    private async Task RefreshAsync()
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            cts.CancelAfter(RefreshTimeout);
            var readAt = _clock.GetUtcNow().UtcDateTime;
            await using var scope = _scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<HttpContextCurrentUserAccessor>()
                .ActAs(new CurrentUser(WellKnownUsers.OwnerId, "", UserRole.Admin, null));
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MusicHoarderDbContext>>();
            var jobs = await BackgroundWorkEndpoints.ReadSummariesAsync(
                dbFactory,
                scope.ServiceProvider.GetServices<IBackgroundJobInsight>(),
                _logger,
                cts.Token);
            _snapshot = new Snapshot(readAt, jobs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background work: could not refresh the metrics snapshot");
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    private IEnumerable<Measurement<double>> StateMeasurements()
    {
        foreach (var job in Jobs())
            foreach (var state in BackgroundJobState.All)
                yield return new Measurement<double>(
                    state == job.Summary.State ? 1 : 0,
                    new KeyValuePair<string, object?>(JobTag, job.Summary.Id),
                    new KeyValuePair<string, object?>("state", state));
    }

    /// <summary>A job that could not be read reports only its state: its row's figures are placeholders.</summary>
    private IEnumerable<Measurement<double>> PerJob(Func<BackgroundJobSummaryDto, double?> value)
    {
        foreach (var job in Jobs())
            if (job.Readable && value(job.Summary) is { } v)
                yield return new Measurement<double>(v, new KeyValuePair<string, object?>(JobTag, job.Summary.Id));
    }

    private static double? UnixSeconds(DateTime? utc) =>
        utc is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeSeconds() : null;
}
