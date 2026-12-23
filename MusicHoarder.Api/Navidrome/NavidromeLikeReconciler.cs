using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Navidrome;

/// <summary>
/// Reconciles song likes two ways with Navidrome's Subsonic "starred" state. The merge is a
/// three-way boolean merge against <see cref="SongMetadata.LikeLastSyncedValue"/> scoped to
/// <see cref="SongMetadata.LikeLastSyncedTarget"/> (the server + account agreed at the last sync):
/// whichever side differs from that base is the side that changed, and it wins. Switching to another
/// server or account resets the effective base to null so missing stars on the new account never
/// remove local likes. Each sweep runs against a single connection snapshot and aborts without
/// committing if the configured connection changes mid-flight.
/// </summary>
public sealed class NavidromeLikeReconciler(
    MusicHoarderDbContext db,
    INavidromeClient client,
    IOwnerLookupService ownerLookup,
    IOptionsMonitor<NavidromeOptions> navOptions,
    IOptionsMonitor<MusicEnricherOptions> enricherOptions,
    ILogger<NavidromeLikeReconciler> logger,
    IProviderRegistry? providerRegistry = null)
{
    private const int MaxSongs = 200_000;
    internal const int DbUpdateChunkSize = 1_000;

    private enum PullAction { None, SetLiked, ClearLiked }
    private readonly record struct PersistGroupKey(PullAction Pull, bool? BaseValue, bool ClearNavId);

    // Turning the options switch off stops a sweep in flight, as a changed connection does. With the
    // provider registry the runtime module is the switch, checked once at the start of each sweep.
    private bool SwitchedOn(NavidromeOptions opts) => providerRegistry is not null || opts.Enabled;

    /// <summary>
    /// Whether a row's merge base was agreed with <paramref name="targetKey"/>. A row synced before
    /// targets were recorded has none, and it was synced against the one server configured then:
    /// reading it as a switch would reverse every like or unlike made since the last sweep on the
    /// first sweep after the upgrade.
    /// </summary>
    internal static bool SyncedAgainst(string? recordedTarget, string targetKey) =>
        recordedTarget is null || string.Equals(recordedTarget, targetKey, StringComparison.Ordinal);

    private sealed record MhLikeRow(
        int Id, string? SourcePath, string? DestinationPath, string? MusicBrainzId,
        string? Artist, string? Title, int? DurationSeconds,
        bool IsLiked, bool? LikeLastSyncedValue, string? LikeLastSyncedTarget);

    private sealed class ConnectionGuard : IDisposable
    {
        private readonly IOptionsMonitor<NavidromeOptions> _navOptions;
        private readonly Func<NavidromeOptions, bool> _switchedOn;
        private readonly NavidromeConnection _connection;
        private IDisposable? _changeSub;
        private int _connectionChanged;

        public ConnectionGuard(
            IOptionsMonitor<NavidromeOptions> navOptions,
            Func<NavidromeOptions, bool> switchedOn,
            NavidromeOptions options,
            NavidromeConnection connection,
            INavidromeClient boundClient)
        {
            _navOptions = navOptions;
            _switchedOn = switchedOn;
            Options = options;
            _connection = connection;
            BoundClient = boundClient;
            _changeSub = navOptions.OnChange((updated, _) =>
            {
                if (!switchedOn(updated) || !connection.SameEndpointAndCredentials(NavidromeConnection.From(updated)))
                    Interlocked.Exchange(ref _connectionChanged, 1);
            });
        }

        public NavidromeOptions Options { get; }
        public string TargetKey => _connection.TargetKey;
        public INavidromeClient BoundClient { get; }

        public bool IsCurrent() =>
            Volatile.Read(ref _connectionChanged) == 0
            && _switchedOn(_navOptions.CurrentValue)
            && _connection.SameEndpointAndCredentials(NavidromeConnection.From(_navOptions.CurrentValue));

        public void Dispose() => Interlocked.Exchange(ref _changeSub, null)?.Dispose();
    }

    private async Task<ConnectionGuard?> TryOpenConnectionAsync(CancellationToken ct)
    {
        var opts = navOptions.CurrentValue;
        var connection = opts.HasConnection && (providerRegistry is null
            ? opts.Enabled
            : await providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationNavidrome, ct))
            ? NavidromeConnection.From(opts)
            : null;
        if (connection is null)
            return null;

        return new ConnectionGuard(navOptions, SwitchedOn, opts, connection, client.ForConnection(connection));
    }

    /// <summary>
    /// Full two-way sweep: pull Navidrome stars into MH likes and push MH likes out as stars, per the
    /// three-way merge. Returns a small summary for logging/observability.
    /// </summary>
    public async Task<ReconcileSummary> ReconcileAllAsync(CancellationToken ct)
    {
        using var guard = await TryOpenConnectionAsync(ct);
        if (guard is null)
            return ReconcileSummary.Empty;

        var (sourceDir, destDir) = Dirs();
        var ownerId = ownerLookup.OwnerUserId;

        var starred = await guard.BoundClient.GetStarredSongsAsync(ct);
        if (!guard.IsCurrent())
        {
            logger.LogInformation("Navidrome connection changed during like sweep; aborting before reconciliation.");
            return ReconcileSummary.Empty;
        }

        var starredIndex = new NavidromeSongIndex(starred, guard.Options.FuzzyDurationToleranceSeconds);
        var rows = await LoadRowsAsync(ownerId, ct);

        // Decide per song (pure, no I/O yet).
        var pulls = new List<(int Id, bool Liked)>();
        var baseOnly = new List<(int Id, bool Liked)>();
        var pushStar = new List<(int Id, LikeMatchKey Key, string Query)>();
        var pushUnstar = new List<(int Id, IReadOnlyList<NavidromeSong> Matches)>();
        var switchedTargets = new HashSet<int>();

        foreach (var row in rows)
        {
            var key = BuildKey(row, sourceDir, destDir);
            var matches = starredIndex.Find(key);
            var navStarred = matches.Count > 0;
            var mh = row.IsLiked;
            var sameTarget = SyncedAgainst(row.LikeLastSyncedTarget, guard.TargetKey);
            if (!sameTarget)
                switchedTargets.Add(row.Id);
            var mergeBase = sameTarget ? row.LikeLastSyncedValue : null;

            if (mh == navStarred)
            {
                // Agree on value: record base + target, including a pre-target row's first target,
                // so a later switch of account reads as a switch.
                if (row.LikeLastSyncedTarget != guard.TargetKey || mergeBase != mh) baseOnly.Add((row.Id, mh));
                continue;
            }

            // Disagreement: exactly one side differs from the base (see class remarks).
            var mhChanged = mergeBase is null ? mh : mh != mergeBase.Value;
            if (mhChanged)
            {
                if (mh) pushStar.Add((row.Id, key, BuildSearchQuery(row)));
                else pushUnstar.Add((row.Id, matches));
            }
            else
            {
                pulls.Add((row.Id, navStarred));
            }
        }

        // Apply Navidrome side-effects; only songs whose remote op succeeds get their base advanced.
        var newBase = new Dictionary<int, bool>();
        var resolvedNavId = new Dictionary<int, string>();
        foreach (var (id, liked) in baseOnly) newBase[id] = liked;
        foreach (var (id, liked) in pulls) newBase[id] = liked;

        // Resolve pushStar matches with bounded concurrency.
        var resolvedPushStars = new IReadOnlyList<NavidromeSong>?[pushStar.Count];
        if (pushStar.Count > 0)
        {
            var maxConcurrency = Math.Clamp(guard.Options.SearchConcurrency, 1, 32);
            using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, pushStar.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = searchCts.Token },
                    async (index, token) =>
                    {
                        if (!guard.IsCurrent())
                        {
                            await searchCts.CancelAsync();
                            return;
                        }

                        var (id, key, query) = pushStar[index];
                        var matches = await ResolveMatchesAsync(guard.BoundClient, key, query, guard.Options, token);
                        if (!guard.IsCurrent())
                        {
                            await searchCts.CancelAsync();
                            return;
                        }

                        if (matches.Count == 0)
                        {
                            logger.LogDebug("No Navidrome match to star for song {SongId} (query {Query})", id, query);
                            return; // leave base unchanged → retried next sweep once the track exists in Navidrome
                        }

                        resolvedPushStars[index] = matches;
                    });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !guard.IsCurrent())
            {
                logger.LogInformation("Navidrome connection changed during like sweep; aborting without committing.");
                return ReconcileSummary.Empty;
            }

            if (!guard.IsCurrent())
            {
                logger.LogInformation("Navidrome connection changed during like sweep; aborting without committing.");
                return ReconcileSummary.Empty;
            }
        }

        var starItems = new List<(int SongId, IReadOnlyList<NavidromeSong> Matches)>();
        for (var i = 0; i < pushStar.Count; i++)
        {
            if (resolvedPushStars[i] is { Count: > 0 } matches)
                starItems.Add((pushStar[i].Id, matches));
        }

        var unstarItems = new List<(int SongId, IReadOnlyList<NavidromeSong> Matches)>();
        foreach (var (id, matches) in pushUnstar)
        {
            if (matches.Count == 0)
            {
                newBase[id] = false; // nothing starred remotely — already in the target state
                continue;
            }
            unstarItems.Add((id, matches));
        }

        var (starAborted, starOps) = await ApplyBatchedStarsAsync(
            guard, starItems, star: true, newBase, resolvedNavId, ct);
        if (starAborted)
        {
            logger.LogInformation("Navidrome connection changed during like sweep; aborting without committing.");
            return ReconcileSummary.Empty;
        }

        var (unstarAborted, unstarOps) = await ApplyBatchedStarsAsync(
            guard, unstarItems, star: false, newBase, resolvedNavId: null, ct);
        if (unstarAborted)
        {
            logger.LogInformation("Navidrome connection changed during like sweep; aborting without committing.");
            return ReconcileSummary.Empty;
        }

        if (!guard.IsCurrent())
        {
            logger.LogInformation("Navidrome connection changed during like sweep; aborting before commit.");
            return ReconcileSummary.Empty;
        }

        await PersistAsync(pulls, newBase, resolvedNavId, switchedTargets, guard.TargetKey, ownerId, ct);

        var summary = new ReconcileSummary(rows.Count, starred.Count, pulls.Count, starOps, unstarOps);
        if (summary.HasWork)
            logger.LogInformation(
                "Navidrome like sweep: {Songs} songs, {Starred} starred; pulled {Pulls}, starred {Stars}, unstarred {Unstars}",
                summary.SongsConsidered, summary.RemoteStarred, summary.Pulled, summary.Starred, summary.Unstarred);
        return summary;
    }

    /// <summary>
    /// Immediate one-song push (MH → Navidrome) after the user toggles a like, for snappy sync without
    /// waiting for the sweep. Applies MH's current <see cref="SongMetadata.IsLiked"/> to every matching
    /// Navidrome copy and advances the merge base. The sweep still owns the Navidrome → MH direction.
    /// </summary>
    public async Task PushSongAsync(int songId, CancellationToken ct)
    {
        using var guard = await TryOpenConnectionAsync(ct);
        if (guard is null)
            return;

        var ownerId = ownerLookup.OwnerUserId;
        var row = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == songId && s.OwnerUserId == ownerId && s.DeletedAtUtc == null)
            .Select(s => new MhLikeRow(
                s.Id, s.SourcePath, s.DestinationPath, s.MusicBrainzId,
                s.Artist, s.Title, s.DurationSeconds,
                s.LikedAtUtc != null, s.LikeLastSyncedValue, s.LikeLastSyncedTarget))
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return;

        var (sourceDir, destDir) = Dirs();
        var key = BuildKey(row, sourceDir, destDir);

        var matches = await ResolveMatchesAsync(guard.BoundClient, key, BuildSearchQuery(row), guard.Options, ct);
        if (matches.Count == 0)
        {
            logger.LogDebug("No Navidrome match to {Action} for song {SongId}", row.IsLiked ? "star" : "unstar", songId);
            return; // the sweep will retry once the track exists in Navidrome
        }

        if (!guard.IsCurrent())
            return;

        if (await ApplyStarForSongAsync(guard.BoundClient, matches, star: row.IsLiked, ct))
        {
            if (!guard.IsCurrent())
                return;

            var navId = matches[0].Id;
            if (db.Database.IsRelational())
            {
                await db.Songs.IgnoreQueryFilters()
                    .Where(s => s.Id == songId && s.OwnerUserId == ownerId && s.DeletedAtUtc == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.LikeLastSyncedValue, row.IsLiked)
                        .SetProperty(x => x.LikeLastSyncedTarget, guard.TargetKey)
                        .SetProperty(x => x.NavidromeSongId, navId), ct);
            }
            else
            {
                var song = await db.Songs.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(s => s.Id == songId && s.OwnerUserId == ownerId && s.DeletedAtUtc == null, ct);
                if (song is not null)
                {
                    song.MarkLikeSynced(row.IsLiked, guard.TargetKey);
                    song.NavidromeSongId = navId;
                    await db.SaveChangesAsync(ct);
                }
            }
        }
    }

    private static async Task<IReadOnlyList<NavidromeSong>> ResolveMatchesAsync(
        INavidromeClient boundClient, LikeMatchKey key, string query, NavidromeOptions opts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];
        var results = await boundClient.SearchSongsAsync(query, opts.SearchLimit, ct);
        var index = new NavidromeSongIndex(results, opts.FuzzyDurationToleranceSeconds);
        return index.Find(key);
    }

    private async Task<(bool Aborted, int Ops)> ApplyBatchedStarsAsync(
        ConnectionGuard guard,
        List<(int SongId, IReadOnlyList<NavidromeSong> Matches)> items,
        bool star,
        Dictionary<int, bool> newBase,
        Dictionary<int, string>? resolvedNavId,
        CancellationToken ct)
    {
        var ops = 0;
        var index = 0;
        while (index < items.Count)
        {
            if (!guard.IsCurrent())
                return (true, ops);

            // Pack whole songs into each batch up to MaxStarBatchSize Navidrome IDs so multi-copy
            // songs stay together for clean success/fallback attribution.
            var chunk = new List<(int SongId, IReadOnlyList<NavidromeSong> Matches)>();
            var chunkIds = new List<string>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            while (index < items.Count)
            {
                var item = items[index];
                if (chunk.Count > 0 && chunkIds.Count + item.Matches.Count > NavidromeSubsonicClient.MaxStarBatchSize)
                    break;
                chunk.Add(item);
                foreach (var m in item.Matches)
                {
                    if (seenIds.Add(m.Id))
                        chunkIds.Add(m.Id);
                }
                index++;
            }

            try
            {
                if (star) await guard.BoundClient.StarBatchAsync(chunkIds, ct);
                else await guard.BoundClient.UnstarBatchAsync(chunkIds, ct);

                foreach (var (songId, matches) in chunk)
                {
                    newBase[songId] = star;
                    resolvedNavId?[songId] = matches[0].Id;
                    ops += matches.Count;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Batch {Action} of {Count} Navidrome IDs failed; falling back to per-song calls",
                    star ? "star" : "unstar",
                    chunkIds.Count);

                foreach (var (songId, matches) in chunk)
                {
                    if (!guard.IsCurrent())
                        return (true, ops);

                    if (await ApplyStarPerSongAsync(guard.BoundClient, matches, star, ct))
                    {
                        newBase[songId] = star;
                        resolvedNavId?[songId] = matches[0].Id;
                        ops += matches.Count;
                    }
                }
            }
        }

        return (false, ops);
    }

    private async Task<bool> ApplyStarForSongAsync(
        INavidromeClient boundClient, IReadOnlyList<NavidromeSong> matches, bool star, CancellationToken ct)
    {
        var ids = matches.Select(m => m.Id).Distinct(StringComparer.Ordinal).ToList();
        try
        {
            if (star) await boundClient.StarBatchAsync(ids, ct);
            else await boundClient.UnstarBatchAsync(ids, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ids.Count <= 1)
            {
                logger.LogWarning(ex, "Failed to {Action} Navidrome song {NavId}", star ? "star" : "unstar", ids[0]);
                return false;
            }

            logger.LogWarning(
                ex,
                "Batch {Action} of {Count} Navidrome copies failed; falling back to per-copy calls",
                star ? "star" : "unstar",
                ids.Count);
            return await ApplyStarPerSongAsync(boundClient, matches, star, ct);
        }
    }

    private async Task<bool> ApplyStarPerSongAsync(
        INavidromeClient boundClient, IReadOnlyList<NavidromeSong> matches, bool star, CancellationToken ct)
    {
        var allOk = true;
        foreach (var m in matches)
        {
            try
            {
                if (star) await boundClient.StarAsync(m.Id, ct);
                else await boundClient.UnstarAsync(m.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                allOk = false;
                logger.LogWarning(ex, "Failed to {Action} Navidrome song {NavId}", star ? "star" : "unstar", m.Id);
            }
        }
        return allOk;
    }

    private async Task PersistAsync(
        List<(int Id, bool Liked)> pulls,
        Dictionary<int, bool> newBase,
        Dictionary<int, string> resolvedNavId,
        HashSet<int> switchedTargets,
        string targetKey,
        Guid ownerId,
        CancellationToken ct)
    {
        var pullMap = pulls.ToDictionary(p => p.Id, p => p.Liked);
        var ids = newBase.Keys.Union(pullMap.Keys).Distinct().ToList();
        if (ids.Count == 0)
            return;

        if (db.Database.IsRelational())
        {
            var now = DateTime.UtcNow;

            // Rows with a resolved NavidromeSongId (pushStar) each carry a distinct navId; group by
            // (navId, baseValue) and update in chunks without touching tracked entities.
            var handledWithNavId = new HashSet<int>();
            var navIdGroups = new Dictionary<(string NavId, bool? BaseValue), List<int>>();
            foreach (var (id, navId) in resolvedNavId)
            {
                if (pullMap.ContainsKey(id))
                    continue;
                handledWithNavId.Add(id);
                var baseVal = newBase.TryGetValue(id, out var b) ? b : (bool?)null;
                var key = (navId, baseVal);
                if (!navIdGroups.TryGetValue(key, out var list))
                {
                    list = [];
                    navIdGroups[key] = list;
                }
                list.Add(id);
            }

            foreach (var ((navId, baseVal), groupIds) in navIdGroups)
            {
                foreach (var chunk in groupIds.Chunk(DbUpdateChunkSize))
                {
                    await db.Songs.IgnoreQueryFilters()
                        .Where(s => s.OwnerUserId == ownerId && chunk.Contains(s.Id))
                        .ExecuteUpdateAsync(s =>
                        {
                            if (baseVal is { } b)
                            {
                                s.SetProperty(x => x.LikeLastSyncedValue, b);
                                s.SetProperty(x => x.LikeLastSyncedTarget, targetKey);
                            }
                            s.SetProperty(x => x.NavidromeSongId, navId);
                        }, ct);
                }
            }

            // Remaining rows share uniform column updates; group by exact column update signature
            // and apply in bounded ExecuteUpdateAsync chunks.
            var uniformGroups = new Dictionary<PersistGroupKey, List<int>>();
            foreach (var id in ids)
            {
                if (handledWithNavId.Contains(id))
                    continue;

                var pullAction = pullMap.TryGetValue(id, out var liked)
                    ? (liked ? PullAction.SetLiked : PullAction.ClearLiked)
                    : PullAction.None;
                var baseVal = newBase.TryGetValue(id, out var b) ? b : (bool?)null;
                var clearNavId = !resolvedNavId.ContainsKey(id) && switchedTargets.Contains(id);
                var key = new PersistGroupKey(pullAction, baseVal, clearNavId);
                if (!uniformGroups.TryGetValue(key, out var list))
                {
                    list = [];
                    uniformGroups[key] = list;
                }
                list.Add(id);
            }

            foreach (var (key, groupIds) in uniformGroups)
            {
                foreach (var chunk in groupIds.Chunk(DbUpdateChunkSize))
                {
                    await db.Songs.IgnoreQueryFilters()
                        .Where(s => s.OwnerUserId == ownerId && chunk.Contains(s.Id))
                        .ExecuteUpdateAsync(s =>
                        {
                            if (key.Pull == PullAction.SetLiked)
                                s.SetProperty(x => x.LikedAtUtc, x => x.LikedAtUtc ?? now);
                            else if (key.Pull == PullAction.ClearLiked)
                                s.SetProperty(x => x.LikedAtUtc, (DateTime?)null);

                            if (key.BaseValue is { } b)
                            {
                                s.SetProperty(x => x.LikeLastSyncedValue, b);
                                s.SetProperty(x => x.LikeLastSyncedTarget, targetKey);
                            }

                            if (key.ClearNavId)
                                s.SetProperty(x => x.NavidromeSongId, (string?)null);
                        }, ct);
                }
            }

            return;
        }

        // Non-relational fallback (EF InMemory tests): chunk tracked loads and SaveChangesAsync.
        foreach (var chunk in ids.Chunk(DbUpdateChunkSize))
        {
            var songs = await db.Songs.IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == ownerId && chunk.Contains(s.Id))
                .ToListAsync(ct);

            foreach (var song in songs)
            {
                var switchedTarget = !SyncedAgainst(song.LikeLastSyncedTarget, targetKey);
                if (pullMap.TryGetValue(song.Id, out var liked))
                    song.SetLiked(liked);
                if (newBase.TryGetValue(song.Id, out var b))
                    song.MarkLikeSynced(b, targetKey);
                if (resolvedNavId.TryGetValue(song.Id, out var navId))
                    song.NavidromeSongId = navId;
                else if (switchedTarget)
                    song.NavidromeSongId = null;
            }

            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<List<MhLikeRow>> LoadRowsAsync(Guid ownerId, CancellationToken ct)
    {
        var rows = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.OwnerUserId == ownerId && s.DeletedAtUtc == null)
            .OrderBy(s => s.Id)
            .Select(s => new MhLikeRow(
                s.Id, s.SourcePath, s.DestinationPath, s.MusicBrainzId,
                s.Artist, s.Title, s.DurationSeconds,
                s.LikedAtUtc != null, s.LikeLastSyncedValue, s.LikeLastSyncedTarget))
            .Take(MaxSongs + 1)
            .ToListAsync(ct);

        if (rows.Count > MaxSongs)
            logger.LogWarning("Navidrome like sweep capped at {Max} songs; some may not sync", MaxSongs);
        return rows;
    }

    private (string SourceDir, string DestDir) Dirs()
    {
        var e = enricherOptions.CurrentValue;
        return (e.SourceDirectory ?? string.Empty, e.DestinationDirectory ?? string.Empty);
    }

    private static LikeMatchKey BuildKey(MhLikeRow row, string sourceDir, string destDir)
        => NavidromeLikeMatcher.BuildKey(
            row.Id, row.SourcePath, row.DestinationPath, row.MusicBrainzId,
            row.Artist, row.Title, row.DurationSeconds, sourceDir, destDir);

    private static string BuildSearchQuery(MhLikeRow row) => BuildSearchQuery(row.Artist, row.Title);

    private static string BuildSearchQuery(string? artist, string? title)
    {
        title = title?.Trim();
        artist = artist?.Trim();
        if (string.IsNullOrWhiteSpace(title)) return artist ?? string.Empty;
        return string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
    }
}

/// <summary>Small outcome record for one reconcile sweep (logging/observability).</summary>
public sealed record ReconcileSummary(int SongsConsidered, int RemoteStarred, int Pulled, int Starred, int Unstarred)
{
    public static ReconcileSummary Empty { get; } = new(0, 0, 0, 0, 0);
    public bool HasWork => Pulled > 0 || Starred > 0 || Unstarred > 0;
}
