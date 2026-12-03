using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Spotify;

/// <summary>How a sweep ended, for the loop that schedules the next one.</summary>
public readonly record struct SpotifyLikeMirrorSweepResult(bool RateLimited, TimeSpan? RetryAfter = null);

/// <summary>
/// One sweep of saving the library owner's likes to their Spotify Liked Songs and removing them on unlike.
/// <see cref="SpotifyLikeMirror"/> holds the merge base per song and <see cref="SpotifyLikeMirrorRule"/>
/// decides. The background service is the only caller: the like endpoints never talk to Spotify.
/// </summary>
/// <remarks>
/// <para>
/// The sweep must never remove a track the owner did not unlike here. Three things hold that. Every call
/// of a sweep goes through one <see cref="ISpotifyLibraryWriter"/>, so the account whose base was read is
/// the account written to. A write is stored on its rows as pending before it is sent
/// (<see cref="SpotifyLikeMirror.Intend"/>), so a reply that never arrives is settled by asking Spotify,
/// not by guessing. And a removal is skipped while any other liked song could stand for the same track.
/// Where it cannot tell, the mirror does less: a base lost on an account switch leaves a track saved.
/// </para>
/// <para>
/// Songs come from <see cref="LibraryOwner.OnlyLibraryOwner(IQueryable{SongMetadata})"/>: a member's or the
/// demo account's likes are theirs alone and never leave the instance. A soft-deleted song is skipped
/// entirely, so deleting a liked song never unsaves it on Spotify. A track is the song's own Spotify id,
/// else what the catalog holds for its ISRC. The liked-songs match cache is not consulted, because it
/// also matches by artist and title, and a text match could save or remove another recording.
/// </para>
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

    public async Task<SpotifyLikeMirrorSweepResult> ReconcileAsync(CancellationToken ct)
    {
        if (providerRegistry is not null
            && !await providerRegistry.IsEnabledAsync(ProviderModuleIds.IntegrationSpotifyLikes, ct))
            return default;

        var ownerId = ownerLookup.OwnerUserId;
        var settings = await db.SpotifySettings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == ownerId, ct);
        if (settings?.CanSaveLikes != true)
            return default;

        try
        {
            await SweepAsync(ownerId, ct);
        }
        catch (SpotifyNotConnectedException)
        {
        }
        catch (SpotifyRateLimitException ex)
        {
            logger.LogWarning("Spotify rate limited the like mirror (Retry-After {RetryAfter}); the rest waits", ex.RetryAfter);
            return new SpotifyLikeMirrorSweepResult(RateLimited: true, ex.RetryAfter);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                "A like mirror call to Spotify failed with status {Status}; the sweep stopped. A 403 means Spotify has to be reconnected to grant the missing scope.",
                (int?)ex.StatusCode);
        }

        return default;
    }

    /// <summary>
    /// Spotify answered and refused these tracks, so nothing changed there and the rest of the sweep can go
    /// on. Anything else ends the sweep: a rate limit or refused credentials would repeat on every call,
    /// and a 5xx or a reply that never came leaves it unknown whether a write was applied.
    /// </summary>
    private static bool IsRejection(HttpRequestException ex) =>
        (int?)ex.StatusCode is >= 400 and < 500 and not (401 or 403 or 429);

    private async Task SweepAsync(Guid ownerId, CancellationToken ct)
    {
        var library = await spotify.BindLibraryAsync(ct);
        var account = library.AccountId;
        var now = DateTime.UtcNow;

        var rows = await db.SpotifyLikeMirrors.IgnoreQueryFilters()
            .Where(m => m.OwnerUserId == ownerId)
            .ToListAsync(ct);
        var rowBySong = rows.ToDictionary(m => m.SongId);
        SpotifyLikeMirror RowFor(int songId)
        {
            if (rowBySong.TryGetValue(songId, out var row))
                return row;
            row = new SpotifyLikeMirror { OwnerUserId = ownerId, SongId = songId };
            db.SpotifyLikeMirrors.Add(row);
            return rowBySong[songId] = row;
        }

        var counts = new Counts();
        try
        {
            await SettlePendingAsync(library, rows, ct);

            var agreedLiked = rows.Where(m => m.BaseFor(account) == true).Select(m => m.SongId).ToList();
            var candidates = await db.Songs.IgnoreQueryFilters().AsNoTracking()
                .OnlyLibraryOwner()
                .Where(s => s.DeletedAtUtc == null && (s.LikedAtUtc != null || agreedLiked.Contains(s.Id)))
                .Select(s => new Candidate(s.Id, s.LikedAtUtc != null, s.SpotifyId, s.Isrc))
                .ToListAsync(ct);

            var toSave = new List<Candidate>();
            var toRemove = new List<Candidate>();
            foreach (var candidate in candidates)
            {
                rowBySong.TryGetValue(candidate.Id, out var row);
                // Spotify could not say what became of this song's last write, so its base is unknown.
                if (row?.IsPendingFor(account) == true)
                    continue;
                switch (SpotifyLikeMirrorRule.Decide(candidate.Liked, row?.BaseFor(account)))
                {
                    case SpotifyLikeAction.Save: toSave.Add(candidate); break;
                    case SpotifyLikeAction.Remove: toRemove.Add(candidate); break;
                }
            }

            var resolved = await ResolveAsync(toSave, rowBySong, RowFor, now, ct);
            counts.Unresolved = toSave.Count - resolved.Count;
            await SaveAsync(library, resolved, RowFor, now, counts, ct);
            await RemoveAsync(library, toRemove, candidates.Where(c => c.Liked).ToList(), resolved, rowBySong, now, counts, ct);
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

    /// <summary>
    /// Asks Spotify what it holds for every write whose outcome was never recorded, and makes that the base.
    /// Rows left pending for another account are not this account's to settle.
    /// </summary>
    private async Task SettlePendingAsync(
        ISpotifyLibraryWriter library, List<SpotifyLikeMirror> rows, CancellationToken ct)
    {
        var pendingByTrack = rows
            .Where(m => m.IsPendingFor(library.AccountId))
            .ToLookup(m => m.SpotifyTrackId!, StringComparer.Ordinal);

        await InBatchesAsync(
            pendingByTrack.Select(g => g.Key).ToList(),
            async trackIds =>
            {
                var saved = await library.ContainsAsync(trackIds, ct);
                for (var i = 0; i < trackIds.Length; i++)
                    foreach (var row in pendingByTrack[trackIds[i]])
                        row.Settle(saved[i], DateTime.UtcNow);
            },
            ct);
    }

    private async Task<Dictionary<int, string>> ResolveAsync(
        List<Candidate> toSave, Dictionary<int, SpotifyLikeMirror> rowBySong, Func<int, SpotifyLikeMirror> rowFor,
        DateTime now, CancellationToken ct)
    {
        var resolved = new Dictionary<int, string>();
        var lookupsLeft = MaxIsrcLookupsPerSweep;
        foreach (var candidate in toSave)
        {
            if (ValidTrackId(candidate.SpotifyId) is { } own)
            {
                resolved[candidate.Id] = own;
                continue;
            }

            if (lookupsLeft == 0 || string.IsNullOrWhiteSpace(candidate.Isrc))
                continue;
            if (rowBySong.GetValueOrDefault(candidate.Id)?.ResolveAttemptedAtUtc is { } attempted
                && now - attempted < ResolveRetryAfter)
                continue;

            lookupsLeft--;
            var lookup = await isrcResolver.LookupTrackIdByIsrcAsync(candidate.Isrc, ct);
            if (!lookup.Answered)
            {
                // The catalog is unreachable or rate limited, which the next lookup would meet too.
                lookupsLeft = 0;
                continue;
            }

            if (ValidTrackId(lookup.TrackId) is { } found)
            {
                resolved[candidate.Id] = found;
                continue;
            }

            var row = rowFor(candidate.Id);
            row.ResolveAttemptedAtUtc = now;
            row.UpdatedAtUtc = now;
        }

        return resolved;
    }

    private async Task SaveAsync(
        ISpotifyLibraryWriter library, Dictionary<int, string> resolved, Func<int, SpotifyLikeMirror> rowFor,
        DateTime now, Counts counts, CancellationToken ct)
    {
        var rowsByTrack = resolved
            .GroupBy(kv => kv.Value, kv => rowFor(kv.Key), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var notSaved = new List<string>();
        await InBatchesAsync(
            rowsByTrack.Keys.ToList(),
            async trackIds =>
            {
                var saved = await library.ContainsAsync(trackIds, ct);
                for (var i = 0; i < trackIds.Length; i++)
                {
                    if (!saved[i])
                    {
                        notSaved.Add(trackIds[i]);
                        continue;
                    }
                    foreach (var row in rowsByTrack[trackIds[i]])
                    {
                        row.Agree(library.AccountId, trackIds[i], liked: true, DateTime.UtcNow);
                        counts.Adopted++;
                    }
                }
            },
            ct);

        counts.Saved += await WriteAsync(library, liked: true, notSaved, rowsByTrack, now, ct);
    }

    private async Task RemoveAsync(
        ISpotifyLibraryWriter library, List<Candidate> toRemove, List<Candidate> liked, Dictionary<int, string> resolved,
        Dictionary<int, SpotifyLikeMirror> rowBySong, DateTime now, Counts counts, CancellationToken ct)
    {
        // Every way a liked song can name a track: a copy whose own lookup failed this sweep still
        // stands for the track through the id or ISRC it shares with the song being unliked.
        var likedTracks = liked
            .SelectMany(c => new[]
            {
                ValidTrackId(c.SpotifyId),
                resolved.GetValueOrDefault(c.Id),
                rowBySong.GetValueOrDefault(c.Id)?.SpotifyTrackId,
            })
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var likedIsrcs = liked.Select(c => NormalizedIsrc(c.Isrc)).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var rowsByTrack = new Dictionary<string, List<SpotifyLikeMirror>>(StringComparer.Ordinal);
        foreach (var candidate in toRemove)
        {
            var row = rowBySong[candidate.Id];
            var trackId = ValidTrackId(row.SpotifyTrackId);
            if (trackId is null)
            {
                row.Settle(liked: false, now);
                continue;
            }

            // The base stays liked, so the removal is decided again each sweep and goes through once
            // the last copy standing for the track is unliked too.
            var stillLiked = likedTracks.Contains(trackId)
                || (ValidTrackId(candidate.SpotifyId) is { } own && likedTracks.Contains(own))
                || (NormalizedIsrc(candidate.Isrc) is { } isrc && likedIsrcs.Contains(isrc));
            if (stillLiked)
                continue;

            if (!rowsByTrack.TryGetValue(trackId, out var sameTrack))
                rowsByTrack[trackId] = sameTrack = [];
            sameTrack.Add(row);
        }

        counts.Removed += await WriteAsync(library, liked: false, rowsByTrack.Keys.ToList(), rowsByTrack, now, ct);
    }

    /// <summary>
    /// Saves or removes tracks, a batch at a time. A batch's rows are stored as pending before it is sent,
    /// so whatever happens to the call, the next sweep knows a write may have landed. Returns how many
    /// songs the writes covered.
    /// </summary>
    private async Task<int> WriteAsync(
        ISpotifyLibraryWriter library, bool liked, IReadOnlyList<string> trackIds,
        IReadOnlyDictionary<string, List<SpotifyLikeMirror>> rowsByTrack, DateTime now, CancellationToken ct)
    {
        var written = 0;
        foreach (var batch in trackIds.Chunk(SpotifyApiService.MaxLibraryUris))
        {
            foreach (var trackId in batch)
                foreach (var row in rowsByTrack[trackId])
                    row.Intend(library.AccountId, trackId, liked, now);
            await db.SaveChangesAsync(ct);

            await InBatchesAsync(
                batch,
                async sent =>
                {
                    if (liked)
                        await library.SaveAsync(sent, ct);
                    else
                        await library.RemoveAsync(sent, ct);
                    // Stamped when Spotify answered, not when the sweep began: the liked songs import
                    // skips a row that changed after it read its page.
                    foreach (var row in sent.SelectMany(trackId => rowsByTrack[trackId]))
                    {
                        row.Settle(liked, DateTime.UtcNow);
                        written++;
                    }
                },
                ct,
                refused: trackId => rowsByTrack[trackId].ForEach(row => row.Withdraw(DateTime.UtcNow)));
        }

        return written;
    }

    /// <summary>
    /// Runs <paramref name="call"/> over <paramref name="trackIds"/> in batches Spotify accepts. A batch
    /// Spotify rejects is retried track by track, so one bad track cannot hold back its neighbours, and
    /// each track it still rejects is handed to <paramref name="refused"/>.
    /// </summary>
    private async Task InBatchesAsync(
        IReadOnlyList<string> trackIds, Func<string[], Task> call, CancellationToken ct, Action<string>? refused = null)
    {
        async Task<bool> TryAsync(string[] batch)
        {
            try
            {
                await call(batch);
                return true;
            }
            catch (HttpRequestException ex) when (IsRejection(ex))
            {
                logger.LogWarning("Spotify rejected a like mirror call for {Count} track(s) with {Status}", batch.Length, (int?)ex.StatusCode);
                if (batch.Length == 1)
                    refused?.Invoke(batch[0]);
                return false;
            }
        }

        foreach (var batch in trackIds.Chunk(SpotifyApiService.MaxLibraryUris))
        {
            ct.ThrowIfCancellationRequested();
            if (await TryAsync(batch) || batch.Length == 1)
                continue;
            foreach (var trackId in batch)
                await TryAsync([trackId]);
        }
    }

    private static string? ValidTrackId(string? id) =>
        id is { Length: 22 } && id.All(char.IsAsciiLetterOrDigit) ? id : null;

    private static string? NormalizedIsrc(string? isrc) =>
        string.IsNullOrWhiteSpace(isrc) ? null : isrc.Trim().ToUpperInvariant();
}
