using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Keeps each owner's <see cref="InboxNameCountSnapshot"/> current, so <c>GET /api/inbox/name-counts</c>
/// reads one row instead of running the three name detectors over the library.
/// <para>
/// A stored count is right exactly while <see cref="IInboxNameCounter.StampAsync"/> still equals the
/// stamp stored beside it. Taking that stamp is a pass over every song (about 200 ms on a 21,000-song
/// library), so the loop first reads Postgres's write counters for the same tables
/// (<see cref="IInboxNameCounter.ActivityAsync"/>, a catalog read) every
/// <see cref="MusicEnricherOptions.InboxNameCountPollSeconds"/>, and stamps only when they moved, at
/// most once per <see cref="MusicEnricherOptions.InboxNameCountMinRecountSeconds"/>. A play or a like
/// moves the counters but not the stamp, so it costs a stamp and no recount.
/// </para>
/// <para>
/// A decision on the Inbox's name pages calls <see cref="MarkStale"/>: the next read of a count waits
/// for a recount instead of returning the row from before the decision, and the loop recounts at
/// once. Only the library's own writes can leave a count behind: Postgres publishes an idle
/// writer's counters about 10 s after its commit, so for up to that plus one poll plus the gap.
/// </para>
/// </summary>
public sealed class InboxNameCountRefresher(
    IServiceScopeFactory scopes,
    IOptions<MusicEnricherOptions> options,
    BackgroundWorkStatus status,
    TimeProvider time,
    ILogger<InboxNameCountRefresher> logger) : BackgroundService
{
    /// <summary>Recounts even with the write counters still, in case statistics are switched off.</summary>
    private static readonly TimeSpan FullCheckEvery = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _recount = new(1, 1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private long _generation;
    private readonly ConcurrentDictionary<Guid, long> _countedAtGeneration = new();

    /// <summary>Something a count depends on was just changed by a person; recount before answering again.</summary>
    public void MarkStale()
    {
        Interlocked.Increment(ref _generation);
        _wake.Writer.TryWrite(true);
    }

    /// <summary>The owner's stored counts, recounted first when none are stored or a decision made them stale.</summary>
    public async Task<InboxNameCounts> GetAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (!IsStale(ownerUserId))
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var row = await db.InboxNameCounts.AsNoTracking().IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.OwnerUserId == ownerUserId, ct);
            if (row is not null)
                return new InboxNameCounts(row.Artists, row.Albums);
        }

        return (await RefreshAsync(ownerUserId, ct)).Counts;
    }

    /// <summary>
    /// Recounts the owner's row unless its stored stamp still matches the inputs. Returns whether it
    /// recounted.
    /// </summary>
    public async Task<(InboxNameCounts Counts, bool Recounted)> RefreshAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        await _recount.WaitAsync(ct);
        try
        {
            // Read before the inputs: a decision landing mid-count leaves this owner stale.
            var generation = Interlocked.Read(ref _generation);
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var counter = scope.ServiceProvider.GetRequiredService<IInboxNameCounter>();

            var stamp = await counter.StampAsync(ownerUserId, ct);
            var row = await db.InboxNameCounts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.OwnerUserId == ownerUserId, ct);
            var recounted = false;
            if (row is null || stamp is null || row.InputStamp is null || !row.InputStamp.AsSpan().SequenceEqual(stamp))
            {
                var counts = await counter.CountAsync(ownerUserId, ct);
                row ??= db.InboxNameCounts.Add(new InboxNameCountSnapshot { OwnerUserId = ownerUserId }).Entity;
                row.Artists = counts.Artists;
                row.Albums = counts.Albums;
                row.InputStamp = stamp;
                row.ComputedAtUtc = time.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(ct);
                recounted = true;
            }

            _countedAtGeneration[ownerUserId] = generation;
            return (new InboxNameCounts(row.Artists, row.Albums), recounted);
        }
        finally
        {
            _recount.Release();
        }
    }

    private bool IsStale(Guid ownerUserId) =>
        _countedAtGeneration.GetValueOrDefault(ownerUserId) < Interlocked.Read(ref _generation);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = TimeSpan.FromSeconds(options.Value.InboxNameCountPollSeconds);
        var minGap = TimeSpan.FromSeconds(options.Value.InboxNameCountMinRecountSeconds);
        string? checkedActivity = null;
        var checkedAt = DateTime.MinValue;
        status.Idle(BackgroundJobIds.InboxNameCounts, time.GetUtcNow().UtcDateTime + poll);

        while (!stoppingToken.IsCancellationRequested)
        {
            bool woken;
            try
            {
                woken = await WaitAsync(poll, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                string? activity;
                using (var scope = scopes.CreateScope())
                    activity = await scope.ServiceProvider.GetRequiredService<IInboxNameCounter>().ActivityAsync(stoppingToken);

                var now = time.GetUtcNow().UtcDateTime;
                // Off Postgres there is nothing to watch, and every check recounts: only decisions do.
                var due = woken
                    || (activity is not null && now - checkedAt >= minGap
                        && (activity != checkedActivity || now - checkedAt >= FullCheckEvery));
                if (!due)
                {
                    // A failed pass leaves its activity unseen and stays reported until it is retried.
                    if (activity == checkedActivity)
                        status.Idle(BackgroundJobIds.InboxNameCounts, now + poll);
                    continue;
                }

                status.Working(BackgroundJobIds.InboxNameCounts);
                checkedAt = now;
                var recounted = await RefreshEveryOwnerAsync(stoppingToken);
                // Only once every owner is current: a failed pass leaves the activity unseen, so the
                // next pass after the gap tries again.
                checkedActivity = activity;
                status.Idle(BackgroundJobIds.InboxNameCounts, time.GetUtcNow().UtcDateTime + poll, worked: recounted > 0);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Inbox name count refresh failed");
                status.Failing(BackgroundJobIds.InboxNameCounts, ex, time.GetUtcNow().UtcDateTime + poll);
            }
        }
    }

    /// <summary>
    /// Every owner who has asked for counts has a row; those still able to ask (an enabled admin) are
    /// kept current.
    /// </summary>
    private async Task<int> RefreshEveryOwnerAsync(CancellationToken ct)
    {
        List<Guid> owners;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            owners = await db.InboxNameCounts.IgnoreQueryFilters()
                .Where(r => db.Users.IgnoreQueryFilters()
                    .Any(u => u.Id == r.OwnerUserId && u.Role == UserRole.Admin && !u.IsDisabled))
                .Select(r => r.OwnerUserId)
                .ToListAsync(ct);
        }

        var recounted = 0;
        foreach (var owner in owners)
        {
            if ((await RefreshAsync(owner, ct)).Recounted)
                recounted++;
        }
        return recounted;
    }

    /// <summary>True when <see cref="MarkStale"/> ended the wait early.</summary>
    private async Task<bool> WaitAsync(TimeSpan poll, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(poll);
        try
        {
            return await _wake.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
