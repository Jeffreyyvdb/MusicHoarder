using System.Net;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Spotify;

/// <summary>
/// One sweep of saving the library owner's likes to their Spotify Liked Songs and removing them on unlike.
/// <see cref="SpotifyLikeMirror"/> holds the merge base per song, <see cref="SpotifyLikeMirrorRule"/> decides,
/// and a base only advances after its remote call succeeded, so whatever failed is decided again next sweep.
/// The background service is the only caller: the like endpoints never talk to Spotify.
/// </summary>
/// <remarks>
/// Songs come from <see cref="LibraryOwner.OnlyLibraryOwner(IQueryable{SongMetadata})"/>: a member's or the
/// demo account's likes are theirs alone and never leave the instance. A soft-deleted song is skipped
/// entirely, so deleting a liked song never unsaves it on Spotify. Tracks are identified by id only
/// (the match cache, the enrichment's Spotify id, then ISRC); a text search could save the wrong track.
/// </remarks>
public sealed class SpotifyLikeMirrorReconciler(
    MusicHoarderDbContext db,
    ISpotifyApiService spotify,
    ISpotifyIsrcResolver isrcResolver,
    IOwnerLookupService ownerLookup,
    ILogger<SpotifyLikeMirrorReconciler> logger,
    IProviderRegistry? providerRegistry = null)
{
    internal static readonly TimeSpan ResolveRetryAfter = TimeSpan.FromDays(7);

    // A first sweep over a large library would otherwise make one catalog call per song with an ISRC.
    private const int MaxIsrcLookupsPerSweep = 200;

    private sealed record Candidate(int Id, bool Liked, string? SpotifyId, string? Isrc);

    public async Task ReconcileAsync(CancellationToken ct)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationSpotifyLikes, ct))
            return;

        var ownerId = ownerLookup.OwnerUserId;
        var settings = await db.SpotifySettings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);
        if (settings?.CanSaveLikes != true)
            return;

        try
        {
            await SweepAsync(ownerId, ct);
        }
        catch (SpotifyNotConnectedException)
        {
        }
        catch (SpotifyRateLimitException ex)
        {
            logger.LogWarning("Spotify rate limited the like mirror; the rest waits for the next sweep ({Message})", ex.Message);
        }
        catch (HttpRequestException ex) when (StopsSweep(ex))
        {
            logger.LogWarning("Spotify answered the like mirror with {Status}; the sweep stopped. Reconnecting Spotify grants any missing scope.", (int?)ex.StatusCode);
        }
    }

    private static bool StopsSweep(HttpRequestException ex) =>
        ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private async Task SweepAsync(Guid ownerId, CancellationToken ct)
    {
        var accountId = await spotify.GetCurrentUserIdAsync(ct);

        var mirrors = await db.SpotifyLikeMirrors.IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId)
            .ToListAsync(ct);
        var mirrorBySong = mirrors.ToDictionary(m => m.SongId);

        bool? BaseOf(SpotifyLikeMirror? row) =>
            row is not null && row.SpotifyAccountId == accountId ? row.LastSyncedLiked : null;

        var agreedLiked = mirrors.Where(m => BaseOf(m) == true).Select(m => m.SongId).ToList();
        var candidates = await db.Songs.IgnoreQueryFilters().AsNoTracking()
            .OnlyLibraryOwner()
            .Where(s => s.DeletedAtUtc == null && (s.LikedAtUtc != null || agreedLiked.Contains(s.Id)))
            .Select(s => new Candidate(s.Id, s.LikedAtUtc != null, s.SpotifyId, s.Isrc))
            .ToListAsync(ct);

        var toSave = new List<Candidate>();
        var toRemove = new List<Candidate>();
        foreach (var candidate in candidates)
        {
            mirrorBySong.TryGetValue(candidate.Id, out var row);
            switch (SpotifyLikeMirrorRule.Decide(candidate.Liked, BaseOf(row)))
            {
                case SpotifyLikeAction.Save: toSave.Add(candidate); break;
                case SpotifyLikeAction.Remove: toRemove.Add(candidate); break;
            }
        }

        if (toSave.Count == 0 && toRemove.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var counts = new Counts();
        try
        {
            var resolved = await ResolveAsync(ownerId, toSave, mirrorBySong, now, ct);
            counts.Unresolved = toSave.Count - resolved.Count;

            await SaveAsync(ownerId, accountId, resolved, mirrorBySong, now, counts, ct);

            var keep = candidates.Where(c => c.Liked)
                .Select(c => resolved.TryGetValue(c.Id, out var id) ? id
                    : mirrorBySong.TryGetValue(c.Id, out var row) && BaseOf(row) == true ? row.SpotifyTrackId : null)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            await RemoveAsync(accountId, toRemove, mirrorBySong, keep, now, counts, ct);
        }
        finally
        {
            await db.SaveChangesAsync(CancellationToken.None);
            if (counts.Saved + counts.Adopted + counts.Removed > 0)
                logger.LogInformation(
                    "Spotify like mirror: saved {Saved}, already saved {Adopted}, removed {Removed}, no Spotify track found for {Unresolved}",
                    counts.Saved, counts.Adopted, counts.Removed, counts.Unresolved);
        }
    }

    private sealed class Counts
    {
        public int Saved, Adopted, Removed, Unresolved;
    }

    private SpotifyLikeMirror RowFor(Guid ownerId, int songId, Dictionary<int, SpotifyLikeMirror> bySong)
    {
        if (bySong.TryGetValue(songId, out var row))
            return row;
        row = new SpotifyLikeMirror { OwnerUserId = ownerId, SongId = songId };
        db.SpotifyLikeMirrors.Add(row);
        bySong[songId] = row;
        return row;
    }

    private async Task<Dictionary<int, string>> ResolveAsync(
        Guid ownerId, List<Candidate> toSave, Dictionary<int, SpotifyLikeMirror> mirrorBySong, DateTime now, CancellationToken ct)
    {
        var saveIds = toSave.Select(c => c.Id).ToList();
        var matches = await db.SpotifyTrackLibraryMatches.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.OwnerUserId == ownerId
                && m.MatchStatus == (int)ComparisonMatchStatus.InLibrary
                && m.MatchedSongId != null
                && saveIds.Contains(m.MatchedSongId.Value))
            .Select(m => new { SongId = m.MatchedSongId!.Value, m.SpotifyTrackId, m.SpotifyAddedAtUtc, m.MatchConfidence })
            .ToListAsync(ct);
        // A track the owner already has in Liked Songs is the one to prefer: saving it again is a no-op.
        var matchBySong = matches
            .OrderByDescending(m => m.SpotifyAddedAtUtc != null)
            .ThenByDescending(m => m.MatchConfidence)
            .ThenBy(m => m.SpotifyTrackId, StringComparer.Ordinal)
            .GroupBy(m => m.SongId)
            .ToDictionary(g => g.Key, g => g.First().SpotifyTrackId);

        var resolved = new Dictionary<int, string>();
        var isrcLookups = 0;
        foreach (var candidate in toSave)
        {
            mirrorBySong.TryGetValue(candidate.Id, out var row);

            var trackId = ValidTrackId(matchBySong.GetValueOrDefault(candidate.Id))
                ?? ValidTrackId(candidate.SpotifyId)
                ?? ValidTrackId(row?.SpotifyTrackId);

            if (trackId is null && (row?.ResolveAttemptedAtUtc is not { } attempted || now - attempted >= ResolveRetryAfter)
                && isrcLookups < MaxIsrcLookupsPerSweep)
            {
                if (!string.IsNullOrWhiteSpace(candidate.Isrc))
                {
                    isrcLookups++;
                    trackId = ValidTrackId(await isrcResolver.ResolveTrackIdByIsrcAsync(candidate.Isrc, ct));
                }
                row = RowFor(ownerId, candidate.Id, mirrorBySong);
                row.ResolveAttemptedAtUtc = now;
                row.UpdatedAtUtc = now;
            }

            if (trackId is null)
            {
                if (row is not null && row.SpotifyTrackId is not null)
                {
                    row.SpotifyTrackId = null;
                    row.UpdatedAtUtc = now;
                }
                continue;
            }

            row = RowFor(ownerId, candidate.Id, mirrorBySong);
            if (row.SpotifyTrackId != trackId)
            {
                row.SpotifyTrackId = trackId;
                row.UpdatedAtUtc = now;
            }
            resolved[candidate.Id] = trackId;
        }

        return resolved;
    }

    private async Task SaveAsync(
        Guid ownerId, string accountId, Dictionary<int, string> resolved, Dictionary<int, SpotifyLikeMirror> mirrorBySong,
        DateTime now, Counts counts, CancellationToken ct)
    {
        var songsByTrack = resolved.ToLookup(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);
        void Advance(string trackId, bool alreadySaved)
        {
            foreach (var songId in songsByTrack[trackId])
            {
                var row = RowFor(ownerId, songId, mirrorBySong);
                row.SpotifyAccountId = accountId;
                row.LastSyncedLiked = true;
                row.UpdatedAtUtc = now;
                if (alreadySaved) counts.Adopted++; else counts.Saved++;
            }
        }

        var notSaved = new List<string>();
        await InBatchesAsync(
            songsByTrack.Select(g => g.Key).ToList(),
            ids => spotify.AreTracksSavedAsync(ids, ct),
            (trackId, saved) =>
            {
                if (saved) Advance(trackId, alreadySaved: true);
                else notSaved.Add(trackId);
            },
            ct);

        await InBatchesAsync(
            notSaved,
            async ids =>
            {
                await spotify.SaveTracksAsync(ids, ct);
                return ids.Select(_ => true).ToList();
            },
            (trackId, _) => Advance(trackId, alreadySaved: false),
            ct);
    }

    private async Task RemoveAsync(
        string accountId, List<Candidate> toRemove, Dictionary<int, SpotifyLikeMirror> mirrorBySong,
        HashSet<string> keep, DateTime now, Counts counts, CancellationToken ct)
    {
        void MarkUnliked(int songId)
        {
            var row = mirrorBySong[songId];
            row.SpotifyAccountId = accountId;
            row.LastSyncedLiked = false;
            row.UpdatedAtUtc = now;
        }

        var tracksToRemove = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var candidate in toRemove)
        {
            var trackId = ValidTrackId(mirrorBySong[candidate.Id].SpotifyTrackId);
            // Another song that is still liked stands for the same Spotify track: it stays saved.
            if (trackId is null || keep.Contains(trackId))
            {
                MarkUnliked(candidate.Id);
                continue;
            }
            if (!tracksToRemove.TryGetValue(trackId, out var songIds))
                tracksToRemove[trackId] = songIds = [];
            songIds.Add(candidate.Id);
        }

        await InBatchesAsync(
            tracksToRemove.Keys.ToList(),
            async ids =>
            {
                await spotify.RemoveSavedTracksAsync(ids, ct);
                return ids.Select(_ => true).ToList();
            },
            (trackId, _) =>
            {
                foreach (var songId in tracksToRemove[trackId])
                {
                    MarkUnliked(songId);
                    counts.Removed++;
                }
            },
            ct);
    }

    /// <summary>
    /// Runs <paramref name="call"/> over <paramref name="ids"/> in batches Spotify accepts and hands each
    /// answer to <paramref name="apply"/> as it arrives. A batch Spotify rejects is retried id by id, so one
    /// bad track cannot hold back its neighbours; whatever still fails is left for the next sweep. Rate
    /// limits and refused credentials end the sweep.
    /// </summary>
    private async Task InBatchesAsync(
        IReadOnlyList<string> ids,
        Func<IReadOnlyList<string>, Task<IReadOnlyList<bool>>> call,
        Action<string, bool> apply,
        CancellationToken ct)
    {
        async Task<bool> TryAsync(string[] batch)
        {
            try
            {
                var answers = await call(batch);
                for (var i = 0; i < batch.Length; i++)
                    apply(batch[i], answers[i]);
                return true;
            }
            catch (HttpRequestException ex) when (!StopsSweep(ex))
            {
                logger.LogWarning("Spotify rejected a like mirror call for {Count} track(s) with {Status}", batch.Length, (int?)ex.StatusCode);
                return false;
            }
        }

        foreach (var batch in ids.Chunk(SpotifyApiService.MaxLibraryUris))
        {
            ct.ThrowIfCancellationRequested();
            if (await TryAsync(batch) || batch.Length == 1)
                continue;
            foreach (var id in batch)
                await TryAsync([id]);
        }
    }

    private static string? ValidTrackId(string? id) =>
        id is { Length: 22 } && id.All(char.IsAsciiLetterOrDigit) ? id : null;
}
