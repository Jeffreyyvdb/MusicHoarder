using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.EndpointFilters;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;

namespace MusicHoarder.Api.Endpoints;

public record DuplicateResolveRequest(int KeeperId, int[] LoserIds);

public record DuplicateSongStateSnapshot(
    int SongId,
    bool IsDuplicate,
    int? DuplicateOfId,
    DuplicateFlagOwner DuplicateFlaggedBy,
    DateTime? DuplicateKeeperPinnedAtUtc);

public record DuplicateUnresolveRequest(DuplicateSongStateSnapshot[] PreviousStates);

public record DuplicateDismissRequest(int[] SongIds);

public record DuplicateLinkPair(int SongIdLow, int SongIdHigh);

public record DuplicateUndismissRequest(
    DuplicateLinkPair[]? RestoredActiveLinks,
    DuplicateLinkPair[]? RemoveCreatedLinks,
    DuplicateSongStateSnapshot[]? PreviousSongStates);

/// <summary>
/// Resolution actions for song duplicate clusters. Non-destructive by design: resolving never
/// touches files or soft-deletes rows — losers are flagged <c>IsDuplicate</c> (excluded from
/// build/heal/grading) and remain inspectable and reversible; an already-built loser's destination
/// file is left in place.
/// </summary>
public static class DuplicatesEndpoints
{
    // One detection pass at a time; it's a DB-only sweep, so no JobManager step is involved.
    private static readonly SemaphoreSlim DetectGate = new(1, 1);

    public static IEndpointRouteBuilder MapDuplicatesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/library/duplicates/detect", DetectNow)
            .WithName("DetectDuplicates")
            .WithSummary("Run duplicate detection now (also runs automatically after every fingerprint pass).")
            .WithTags("Library").RequireAdmin();

        app.MapPost("/api/library/duplicates/resolve", Resolve)
            .WithName("ResolveDuplicates")
            .WithSummary("Choose the keeper of a duplicate cluster; the choice is pinned so detection re-runs never overturn it.")
            .WithTags("Library").RequireAdmin();

        app.MapPost("/api/library/duplicates/unresolve", Unresolve)
            .WithName("UnresolveDuplicates")
            .WithSummary("Undo a prior duplicate resolution by restoring each song's previous duplicate flags and keeper pin.")
            .WithTags("Library").RequireAdmin();

        app.MapPost("/api/library/duplicates/dismiss", Dismiss)
            .WithName("DismissDuplicates")
            .WithSummary("Mark a set of songs as NOT duplicates of each other; the dismissal persists across detection re-runs.")
            .WithTags("Library").RequireAdmin();

        app.MapPost("/api/library/duplicates/undismiss", Undismiss)
            .WithName("UndismissDuplicates")
            .WithSummary("Undo a prior 'not duplicates' dismissal by restoring active links, removing placeholder links, and restoring prior duplicate flags.")
            .WithTags("Library").RequireAdmin();

        return app;
    }

    internal static async Task<IResult> DetectNow(IDuplicateDetectionService detection, CancellationToken ct)
    {
        if (!await DetectGate.WaitAsync(0, ct))
            return Results.Conflict(new { message = "Duplicate detection is already running." });

        try
        {
            var result = await detection.DetectDuplicatesAsync(ct);
            return Results.Ok(result);
        }
        finally
        {
            DetectGate.Release();
        }
    }

    private static DuplicateSongStateSnapshot SnapshotOf(SongMetadata song) =>
        new(song.Id, song.IsDuplicate, song.DuplicateOfId, song.DuplicateFlaggedBy, song.DuplicateKeeperPinnedAtUtc);

    private static void RestoreSnapshot(SongMetadata song, DuplicateSongStateSnapshot snapshot)
    {
        song.DuplicateKeeperPinnedAtUtc = snapshot.DuplicateKeeperPinnedAtUtc;
        if (snapshot.IsDuplicate && snapshot.DuplicateOfId is int duplicateOfId)
            song.MarkAsDuplicate(duplicateOfId, snapshot.DuplicateFlaggedBy);
        else
            song.ClearDuplicate();
    }

    internal static async Task<IResult> Resolve(
        DuplicateResolveRequest request, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (request.LoserIds is not { Length: > 0 })
            return Results.BadRequest(new { message = "At least one loser id is required." });
        if (request.LoserIds.Contains(request.KeeperId))
            return Results.BadRequest(new { message = "The keeper cannot also be a loser." });

        var loserIds = request.LoserIds.Distinct().ToArray();
        var ids = loserIds.Append(request.KeeperId).Distinct().ToList();
        // The per-user query filter scopes the lookup — a foreign song id resolves to "not found".
        var songs = await db.Songs
            .Where(s => ids.Contains(s.Id) && s.DeletedAtUtc == null)
            .ToDictionaryAsync(s => s.Id, ct);

        var missing = ids.Where(id => !songs.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            return Results.NotFound(new { message = $"Song(s) not found: {string.Join(", ", missing)}." });

        var previousStates = ids.Select(id => SnapshotOf(songs[id])).ToArray();

        var keeper = songs[request.KeeperId];
        keeper.DuplicateKeeperPinnedAtUtc = DateTime.UtcNow;
        keeper.ClearDuplicate();

        foreach (var loserId in loserIds)
            songs[loserId].MarkAsDuplicate(keeper.Id, DuplicateFlagOwner.Detection);

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            KeeperId = keeper.Id,
            LoserIds = loserIds,
            PreviousStates = previousStates,
        });
    }

    internal static async Task<IResult> Unresolve(
        DuplicateUnresolveRequest request, MusicHoarderDbContext db, CancellationToken ct)
    {
        if (request.PreviousStates is not { Length: > 0 })
            return Results.BadRequest(new { message = "At least one previous song state is required." });

        var snapshots = request.PreviousStates.DistinctBy(s => s.SongId).ToList();
        var ids = snapshots.Select(s => s.SongId).ToList();
        var songs = await db.Songs
            .Where(s => ids.Contains(s.Id) && s.DeletedAtUtc == null)
            .ToDictionaryAsync(s => s.Id, ct);

        var missing = ids.Where(id => !songs.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            return Results.NotFound(new { message = $"Song(s) not found: {string.Join(", ", missing)}." });

        foreach (var snapshot in snapshots)
            RestoreSnapshot(songs[snapshot.SongId], snapshot);

        await db.SaveChangesAsync(ct);

        return Results.Ok(new { RestoredSongIds = ids.ToArray() });
    }

    internal static async Task<IResult> Dismiss(
        DuplicateDismissRequest request, MusicHoarderDbContext db, ICurrentUserAccessor currentUser,
        CancellationToken ct)
    {
        var ids = request.SongIds?.Distinct().ToList() ?? [];
        if (ids.Count < 2)
            return Results.BadRequest(new { message = "At least two song ids are required." });

        var songs = await db.Songs
            .Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

        var missing = ids.Where(id => !songs.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            return Results.NotFound(new { message = $"Song(s) not found: {string.Join(", ", missing)}." });

        var idSet = ids.ToHashSet();
        var existingLinks = await db.SongDuplicateLinks
            .Where(l => idSet.Contains(l.SongIdLow) && idSet.Contains(l.SongIdHigh))
            .ToDictionaryAsync(l => (l.SongIdLow, l.SongIdHigh), ct);

        var now = DateTime.UtcNow;
        var ownerId = currentUser.UserId != Guid.Empty ? currentUser.UserId : songs.Values.First().OwnerUserId;

        var restoredActiveLinks = new List<DuplicateLinkPair>();
        var removeCreatedLinks = new List<DuplicateLinkPair>();
        var previousSongStates = new List<DuplicateSongStateSnapshot>();

        // Dismiss every pair among the set — creating links detection never made, so future runs
        // pre-respect the decision even if new evidence (e.g. a fingerprint) appears later.
        var ordered = ids.OrderBy(id => id).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                var pair = (Low: ordered[i], High: ordered[j]);
                if (existingLinks.TryGetValue(pair, out var link))
                {
                    if (link.Status != DuplicateLinkStatus.Dismissed)
                    {
                        restoredActiveLinks.Add(new DuplicateLinkPair(pair.Low, pair.High));
                        link.Status = DuplicateLinkStatus.Dismissed;
                        link.DismissedAtUtc = now;
                    }
                }
                else
                {
                    removeCreatedLinks.Add(new DuplicateLinkPair(pair.Low, pair.High));
                    db.SongDuplicateLinks.Add(new SongDuplicateLink
                    {
                        OwnerUserId = ownerId,
                        SongIdLow = pair.Low,
                        SongIdHigh = pair.High,
                        Status = DuplicateLinkStatus.Dismissed,
                        Confidence = DuplicateConfidence.Suspected,
                        Reasons = DuplicateMatchReason.None,
                        DetectedAtUtc = now,
                        DismissedAtUtc = now,
                    });
                }
            }
        }

        // Un-flag members currently marked duplicates *of each other* (a member flagged against a
        // song outside the dismissed set keeps its flag).
        foreach (var song in songs.Values)
        {
            if (song.IsDuplicate && song.DuplicateOfId is int of && idSet.Contains(of))
            {
                previousSongStates.Add(SnapshotOf(song));
                song.ClearDuplicate();
            }
        }

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            DismissedSongIds = ordered,
            RestoredActiveLinks = restoredActiveLinks.ToArray(),
            RemoveCreatedLinks = removeCreatedLinks.ToArray(),
            PreviousSongStates = previousSongStates.ToArray(),
        });
    }

    internal static async Task<IResult> Undismiss(
        DuplicateUndismissRequest request, MusicHoarderDbContext db, CancellationToken ct)
    {
        var restorePairs = (request.RestoredActiveLinks ?? [])
            .Where(p => p.SongIdLow != p.SongIdHigh)
            .Select(p => (Low: Math.Min(p.SongIdLow, p.SongIdHigh), High: Math.Max(p.SongIdLow, p.SongIdHigh)))
            .ToHashSet();
        var removePairs = (request.RemoveCreatedLinks ?? [])
            .Where(p => p.SongIdLow != p.SongIdHigh)
            .Select(p => (Low: Math.Min(p.SongIdLow, p.SongIdHigh), High: Math.Max(p.SongIdLow, p.SongIdHigh)))
            .ToHashSet();
        var songSnapshots = (request.PreviousSongStates ?? [])
            .DistinctBy(s => s.SongId)
            .ToList();

        if (restorePairs.Count == 0 && removePairs.Count == 0 && songSnapshots.Count == 0)
            return Results.BadRequest(new { message = "At least one link or song state to restore is required." });

        var allSongIds = new HashSet<int>();
        foreach (var p in restorePairs)
        {
            allSongIds.Add(p.Low);
            allSongIds.Add(p.High);
        }
        foreach (var p in removePairs)
        {
            allSongIds.Add(p.Low);
            allSongIds.Add(p.High);
        }
        foreach (var s in songSnapshots)
            allSongIds.Add(s.SongId);

        var songs = await db.Songs
            .Where(s => allSongIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

        var missing = allSongIds.Where(id => !songs.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            return Results.NotFound(new { message = $"Song(s) not found: {string.Join(", ", missing)}." });

        var restoredLinks = 0;
        var removedLinks = 0;

        if (restorePairs.Count > 0 || removePairs.Count > 0)
        {
            var links = await db.SongDuplicateLinks
                .Where(l => allSongIds.Contains(l.SongIdLow) && allSongIds.Contains(l.SongIdHigh))
                .ToListAsync(ct);

            foreach (var link in links)
            {
                var key = (link.SongIdLow, link.SongIdHigh);
                if (restorePairs.Contains(key))
                {
                    if (link.Status == DuplicateLinkStatus.Dismissed)
                    {
                        link.Status = DuplicateLinkStatus.Active;
                        link.DismissedAtUtc = null;
                        restoredLinks++;
                    }
                }
                else if (removePairs.Contains(key)
                    && link.Status == DuplicateLinkStatus.Dismissed
                    && link.Reasons == DuplicateMatchReason.None)
                {
                    db.SongDuplicateLinks.Remove(link);
                    removedLinks++;
                }
            }
        }

        foreach (var snapshot in songSnapshots)
            RestoreSnapshot(songs[snapshot.SongId], snapshot);

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            RestoredLinks = restoredLinks,
            RemovedLinks = removedLinks,
            RestoredSongIds = songSnapshots.Select(s => s.SongId).ToArray(),
        });
    }
}
