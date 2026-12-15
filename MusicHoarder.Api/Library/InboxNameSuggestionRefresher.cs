using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// Keeps each owner's <see cref="InboxNameSuggestion"/> rows current, so the Inbox's name counts are a
/// count of rows and its Artist names and Album names pages read rows, instead of running the three
/// name detectors over the library on every request.
/// <para>
/// An owner's rows are right exactly while <see cref="IInboxNameDetector.StampAsync"/> still equals
/// the stamp on their <see cref="InboxNameSuggestionSet"/>. Taking that stamp is a pass over every
/// song (about 200 ms on a 21,000-song library), so the loop first reads Postgres's write counters
/// for the same tables (<see cref="IInboxNameDetector.ActivityAsync"/>, a catalog read) every
/// <see cref="MusicEnricherOptions.InboxNameSuggestionPollSeconds"/>, and stamps only when they moved,
/// at most once per <see cref="MusicEnricherOptions.InboxNameSuggestionMinRecheckSeconds"/>. A play or
/// a like moves the counters but not the stamp, so it costs a stamp and no detection.
/// </para>
/// <para>
/// A person's decision on those pages removes the rows it settles at once (<see cref="SettleAsync"/>)
/// and wakes the loop, which detects again for whatever else the decision changed. Only the library's
/// own writes can leave rows behind: Postgres publishes an idle writer's counters about 10 s after its
/// commit, so for up to that plus one poll plus the gap.
/// </para>
/// </summary>
public sealed class InboxNameSuggestionRefresher(
    IServiceScopeFactory scopes,
    IOptions<MusicEnricherOptions> options,
    BackgroundWorkStatus status,
    TimeProvider time,
    ILogger<InboxNameSuggestionRefresher> logger) : BackgroundService
{
    /// <summary>Detects again even with the write counters still, in case statistics are switched off.</summary>
    private static readonly TimeSpan FullCheckEvery = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, OwnerSlot> _owners = new();
    private long _globalGeneration;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private OwnerSlot SlotFor(Guid ownerUserId) => _owners.GetOrAdd(ownerUserId, static _ => new OwnerSlot());

    public async Task<InboxNameCounts> CountAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        await EnsureDetectedAsync(ownerUserId, ct);
        using var scope = scopes.CreateScope();
        var perKind = await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameSuggestions
            .IgnoreQueryFilters()
            .Where(r => r.OwnerUserId == ownerUserId)
            .GroupBy(r => r.Kind)
            .Select(g => new { Kind = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Kind, g => g.Count, ct);
        int Of(InboxNameSuggestionKind kind) => perKind.GetValueOrDefault(kind);
        return new InboxNameCounts(
            Of(InboxNameSuggestionKind.ArtistSpelling) + Of(InboxNameSuggestionKind.CombinedCredit),
            Of(InboxNameSuggestionKind.AlbumPair) + Of(InboxNameSuggestionKind.SplitAlbum));
    }

    public async Task<ArtistDuplicateReport> ReadArtistsAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        await EnsureDetectedAsync(ownerUserId, ct);
        return new ArtistDuplicateReport(
            await ReadAsync<ArtistDuplicateCluster>(ownerUserId, InboxNameSuggestionKind.ArtistSpelling, ct),
            await ReadAsync<CombinedCreditCandidate>(ownerUserId, InboxNameSuggestionKind.CombinedCredit, ct));
    }

    public async Task<IReadOnlyList<AlbumDuplicatePair>> ReadAlbumPairsAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        await EnsureDetectedAsync(ownerUserId, ct);
        return await ReadAsync<AlbumDuplicatePair>(ownerUserId, InboxNameSuggestionKind.AlbumPair, ct);
    }

    public async Task<IReadOnlyList<AlbumSplitGroup>> ReadSplitAlbumsAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        await EnsureDetectedAsync(ownerUserId, ct);
        return await ReadAsync<AlbumSplitGroup>(ownerUserId, InboxNameSuggestionKind.SplitAlbum, ct);
    }

    /// <summary>
    /// Removes the rows <paramref name="decision"/> settles and forgets the stamp of every set it
    /// touched, then has the next detection find whatever else it changed: at once for a decision
    /// that names no rows (a revert, which the page reads back straight after), from the woken loop
    /// otherwise. Forgetting the stamp is what makes the removal safe: a decision that changed nothing
    /// the stamp covers (a dismissal of two spellings of one key), or a detection that stored a newer
    /// row just before a heal removed every split album, is put right by that next detection instead
    /// of standing until some unrelated write. Acquires only the affected owner's commit lock (or all
    /// tracked owner commit locks in ascending <see cref="Guid"/> order for <see cref="InboxNameDecision.EveryOwner"/>)
    /// and bumps the generation counter so any in-flight detection that started before the decision
    /// discards its stale rows rather than writing them back after.
    /// </summary>
    public async Task SettleAsync(Guid ownerUserId, InboxNameDecision? decision, CancellationToken ct = default)
    {
        var everyOwner = decision?.EveryOwner ?? false;
        if (everyOwner)
        {
            SlotFor(ownerUserId);
            var locks = _owners.OrderBy(static kv => kv.Key).Select(static kv => kv.Value.CommitLock).ToList();
            var acquired = new List<SemaphoreSlim>(locks.Count);
            try
            {
                foreach (var commitLock in locks)
                {
                    await commitLock.WaitAsync(ct);
                    acquired.Add(commitLock);
                }
                Interlocked.Increment(ref _globalGeneration);
                await CommitSettleAsync(ownerUserId, decision, everyOwner: true, ct);
            }
            finally
            {
                for (var i = acquired.Count - 1; i >= 0; i--)
                    acquired[i].Release();
            }
        }
        else
        {
            var slot = SlotFor(ownerUserId);
            await slot.CommitLock.WaitAsync(ct);
            try
            {
                Interlocked.Increment(ref slot.Generation);
                await CommitSettleAsync(ownerUserId, decision, everyOwner: false, ct);
            }
            finally
            {
                slot.CommitLock.Release();
            }
        }

        if (decision is null)
            await RefreshAsync(ownerUserId, ct);
        else
            Wake();
    }

    private async Task CommitSettleAsync(Guid ownerUserId, InboxNameDecision? decision, bool everyOwner, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        if (decision is not null)
        {
            var rows = await db.InboxNameSuggestions.IgnoreQueryFilters()
                .Where(r => r.Kind == decision.Kind && (everyOwner || r.OwnerUserId == ownerUserId))
                .ToListAsync(ct);
            db.InboxNameSuggestions.RemoveRange(rows.Where(decision.Settles));
        }
        foreach (var set in await db.InboxNameSuggestionSets.IgnoreQueryFilters()
                     .Where(s => everyOwner || s.OwnerUserId == ownerUserId)
                     .ToListAsync(ct))
            set.InputStamp = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Asks the loop to look again now rather than at its next poll.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>
    /// Detects the owner's suggestions again unless their stored stamp still matches the inputs.
    /// Runs stamping and detection outside any lock so interactive <see cref="SettleAsync"/> calls and
    /// other owners are never blocked, coalesces concurrent refreshes for the same owner and generation,
    /// and acquires the owner's commit lock only to verify the generation guards and write rows.
    /// Returns whether it detected and committed.
    /// </summary>
    public Task<bool> RefreshAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var slot = SlotFor(ownerUserId);
        InFlightRefresh? existing = null;
        InFlightRefresh? created = null;
        lock (slot.CoalesceGate)
        {
            var ownerGen = Volatile.Read(ref slot.Generation);
            var globalGen = Volatile.Read(ref _globalGeneration);
            if (slot.InFlight is { } current
                && current.OwnerGeneration == ownerGen
                && current.GlobalGeneration == globalGen)
            {
                existing = current;
            }
            else
            {
                created = new InFlightRefresh(
                    ownerGen,
                    globalGen,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                slot.InFlight = created;
            }
        }

        if (existing is not null)
            return existing.Completion.Task.WaitAsync(ct);

        _ = ExecuteCoalescedRefreshAsync(ownerUserId, slot, created!);
        return created!.Completion.Task.WaitAsync(ct);
    }

    private async Task ExecuteCoalescedRefreshAsync(Guid ownerUserId, OwnerSlot slot, InFlightRefresh entry)
    {
        try
        {
            var detected = await RefreshCoreAsync(ownerUserId, slot, entry.OwnerGeneration, entry.GlobalGeneration);
            ClearInFlight(slot, entry);
            entry.Completion.TrySetResult(detected);
        }
        catch (Exception ex)
        {
            ClearInFlight(slot, entry);
            entry.Completion.TrySetException(ex);
            // Observe the faulted task in case every caller cancelled its WaitAsync(ct) before completion.
            _ = entry.Completion.Task.Exception;
        }
    }

    private static void ClearInFlight(OwnerSlot slot, InFlightRefresh entry)
    {
        lock (slot.CoalesceGate)
        {
            if (ReferenceEquals(slot.InFlight, entry))
                slot.InFlight = null;
        }
    }

    private async Task<bool> RefreshCoreAsync(Guid ownerUserId, OwnerSlot slot, long ownerGen, long globalGen)
    {
        byte[]? stamp;
        InboxNameReports reports;
        using (var readScope = scopes.CreateScope())
        {
            var db = readScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var detector = readScope.ServiceProvider.GetRequiredService<IInboxNameDetector>();

            stamp = await detector.StampAsync(ownerUserId);
            var storedStamp = await db.InboxNameSuggestionSets.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.OwnerUserId == ownerUserId)
                .Select(s => s.InputStamp)
                .FirstOrDefaultAsync();
            if (storedStamp is not null && stamp is not null && storedStamp.AsSpan().SequenceEqual(stamp))
                return false;

            // The split-album report is the library owner's whoever reads it: only an admin's rows may hold it.
            var isAdmin = await db.Users.IgnoreQueryFilters()
                .AnyAsync(u => u.Id == ownerUserId && u.Role == UserRole.Admin);
            reports = await detector.DetectAsync(ownerUserId, splitAlbums: isAdmin);
        }

        await slot.CommitLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref slot.Generation) != ownerGen
                || Volatile.Read(ref _globalGeneration) != globalGen)
            {
                Wake();
                return false;
            }

            using var writeScope = scopes.CreateScope();
            var db = writeScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            db.InboxNameSuggestions.RemoveRange(
                await db.InboxNameSuggestions.IgnoreQueryFilters().Where(r => r.OwnerUserId == ownerUserId).ToListAsync());
            db.InboxNameSuggestions.AddRange(Rows(ownerUserId, reports));
            var set = await db.InboxNameSuggestionSets.IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.OwnerUserId == ownerUserId)
                ?? db.InboxNameSuggestionSets.Add(new InboxNameSuggestionSet { OwnerUserId = ownerUserId }).Entity;
            set.InputStamp = stamp;
            set.ComputedAtUtc = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
            return true;
        }
        finally
        {
            slot.CommitLock.Release();
        }
    }

    private async Task EnsureDetectedAsync(Guid ownerUserId, CancellationToken ct)
    {
        using (var scope = scopes.CreateScope())
        {
            if (await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameSuggestionSets
                    .IgnoreQueryFilters().AnyAsync(s => s.OwnerUserId == ownerUserId, ct))
                return;
        }
        await RefreshAsync(ownerUserId, ct);
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(Guid ownerUserId, InboxNameSuggestionKind kind, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var payloads = await scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().InboxNameSuggestions
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(r => r.OwnerUserId == ownerUserId && r.Kind == kind)
            .OrderBy(r => r.Position)
            .Select(r => r.Payload)
            .ToListAsync(ct);
        return [.. payloads.Select(p => JsonSerializer.Deserialize<T>(p, Json)!)];
    }

    internal static T Read<T>(InboxNameSuggestion row) => JsonSerializer.Deserialize<T>(row.Payload, Json)!;

    private static IEnumerable<InboxNameSuggestion> Rows(Guid ownerUserId, InboxNameReports reports)
    {
        IEnumerable<InboxNameSuggestion> Of<T>(InboxNameSuggestionKind kind, IEnumerable<T> items) =>
            items.Select((item, position) => new InboxNameSuggestion
            {
                OwnerUserId = ownerUserId,
                Kind = kind,
                Position = position,
                Payload = JsonSerializer.Serialize(item, Json),
            });

        return Of(InboxNameSuggestionKind.ArtistSpelling, reports.Artists.Clusters)
            .Concat(Of(InboxNameSuggestionKind.CombinedCredit, reports.Artists.CombinedCredits))
            .Concat(Of(InboxNameSuggestionKind.AlbumPair, reports.AlbumPairs))
            .Concat(Of(InboxNameSuggestionKind.SplitAlbum, reports.SplitAlbums));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = TimeSpan.FromSeconds(options.Value.InboxNameSuggestionPollSeconds);
        var minGap = TimeSpan.FromSeconds(options.Value.InboxNameSuggestionMinRecheckSeconds);
        string? checkedActivity = null;
        var checkedAt = DateTime.MinValue;
        status.Idle(BackgroundJobIds.InboxNameSuggestions, time.GetUtcNow().UtcDateTime + poll);

        // The first check runs at once: after a deploy the stored rows may be the last build's.
        var first = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            bool woken;
            try
            {
                woken = !first && await WaitAsync(poll, stoppingToken);
                first = false;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var now = time.GetUtcNow().UtcDateTime;
                var activity = await ReadActivityAsync(now, stoppingToken);
                // Off Postgres there is nothing to watch: only decisions start a pass.
                var due = woken
                    || (activity is not null && now - checkedAt >= minGap
                        && (activity != checkedActivity || now - checkedAt >= FullCheckEvery));
                if (!due)
                {
                    // A failed pass leaves its activity unseen and stays reported until it is retried.
                    if (activity == checkedActivity)
                        status.Idle(BackgroundJobIds.InboxNameSuggestions, now + poll);
                    continue;
                }

                status.Working(BackgroundJobIds.InboxNameSuggestions);
                checkedAt = now;
                var detected = await RefreshEveryOwnerAsync(stoppingToken);
                // Only once every owner is current: a failed pass leaves the activity unseen, so the
                // next pass after the gap tries again.
                checkedActivity = activity;
                status.Idle(BackgroundJobIds.InboxNameSuggestions, time.GetUtcNow().UtcDateTime + poll, worked: detected > 0);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Inbox name suggestion refresh failed");
                status.Failing(BackgroundJobIds.InboxNameSuggestions, ex, time.GetUtcNow().UtcDateTime + poll);
            }
        }
    }

    /// <summary>
    /// The write counters, or, when they cannot be read (a role without access to the statistics
    /// views, say), a value that differs every time: the counters are only a cheap gate in front of
    /// the stamp, and a gate that cannot be read must let every check through, at most once a gap.
    /// </summary>
    private async Task<string?> ReadActivityAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IInboxNameDetector>().ActivityAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read Postgres write counters; checking the stamp instead");
            return $"unreadable {now.Ticks}";
        }
    }

    /// <summary>
    /// Every owner who has read suggestions has a set; those who still can (an enabled admin, or the
    /// demo account) are kept current.
    /// </summary>
    private async Task<int> RefreshEveryOwnerAsync(CancellationToken ct)
    {
        List<Guid> owners;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            owners = await db.InboxNameSuggestionSets.IgnoreQueryFilters()
                .Where(s => db.Users.IgnoreQueryFilters().Any(u => u.Id == s.OwnerUserId
                    && (u.Role == UserRole.Admin || u.Role == UserRole.Demo) && !u.IsDisabled))
                .Select(s => s.OwnerUserId)
                .ToListAsync(ct);
        }

        var detected = 0;
        foreach (var owner in owners)
        {
            if (await RefreshAsync(owner, ct))
                detected++;
        }
        return detected;
    }

    /// <summary>True when <see cref="Wake"/> ended the wait early.</summary>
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

    private sealed class OwnerSlot
    {
        public SemaphoreSlim CommitLock { get; } = new(1, 1);
        public Lock CoalesceGate { get; } = new();
        public long Generation;
        public InFlightRefresh? InFlight;
    }

    private sealed record InFlightRefresh(
        long OwnerGeneration,
        long GlobalGeneration,
        TaskCompletionSource<bool> Completion);
}
