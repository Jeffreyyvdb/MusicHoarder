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
/// demo account's likes are theirs alone and never leave the instance. A soft-deleted song is never saved,
/// removed or a source of tracks, so deleting a liked song never unsaves it on Spotify. It still joins
/// the songs of its recording, so a removal waits for the copies on either side of it.
/// </para>
/// <para>
/// A song is already in Liked Songs when any track linked to its recording is: the Spotify id, the track a
/// wishlist item downloaded, or the track this mirror agreed as liked with the current account, of any song
/// of the recording, which is every song reached through a shared ISRC or an audio-confirmed duplicate
/// (<see cref="LinkRecordingsAsync"/>).
/// That track becomes the base, and an unlike removes it once no song of the recording is liked. Otherwise the recording saves one linked track, and a song with no link takes what
/// the catalog holds for its ISRC, which may be another release. Copies of one recording each resolving on
/// their own once saved one release per copy, and the liked songs import downloaded each again. The
/// liked-songs match cache, a wishlist item skipped because the match cache said the song was owned, and
/// the library builder's path and track-position duplicates are never links: those match by artist and
/// title, and a text match could save or remove another recording. Nor does a song take a track from one
/// the owner dismissed as its duplicate, or from that song's copies proven by audio, even when they share an
/// ISRC or another song was liked as it.
/// </para>
/// </remarks>
public sealed class SpotifyLikeMirrorReconciler(
    MusicHoarderDbContext db,
    ISpotifyApiService spotify,
    ISpotifyIsrcResolver isrcResolver,
    IOwnerLookupService ownerLookup,
    SpotifyLikeSweepGate gate,
    ILogger<SpotifyLikeMirrorReconciler> logger,
    IProviderRegistry? providerRegistry = null)
{
    internal static readonly TimeSpan ResolveRetryAfter = TimeSpan.FromDays(7);

    // A first sweep over a large library would otherwise make one catalog call per song with an ISRC.
    private const int MaxIsrcLookupsPerSweep = 200;

    /// <param name="Keeper">The song this one is an audio-confirmed duplicate of, else itself.</param>
    private sealed record Candidate(int Id, bool Liked, string? SpotifyId, string? Isrc, int Keeper, bool Deleted);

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
            using var turn = await gate.EnterAsync(ct);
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
                .Select(AsCandidate)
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

            var tracks = await ResolveAsync(ownerId, account, toSave, rowBySong, RowFor, now, ct);
            counts.Unresolved = toSave.Count - tracks.Tracks.Count;
            var resolved = await SaveAsync(library, tracks, RowFor, now, counts, ct);
            await RemoveAsync(ownerId, library, toRemove, candidates.Where(c => c.Liked).ToList(), resolved, rowBySong, now, counts, ct);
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

    /// <summary>The tracks each song may be liked as, the one to save first. Songs with none are left out.</summary>
    private async Task<LinkedRecordings> ResolveAsync(
        Guid ownerId, string account, List<Candidate> toSave, Dictionary<int, SpotifyLikeMirror> rowBySong,
        Func<int, SpotifyLikeMirror> rowFor, DateTime now, CancellationToken ct)
    {
        var linked = await LinkRecordingsAsync(ownerId, account, toSave, rowBySong, ct);
        var resolved = linked.Tracks;
        var lookupsLeft = MaxIsrcLookupsPerSweep;
        foreach (var candidate in toSave)
        {
            if (resolved.ContainsKey(candidate.Id))
                continue;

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
                resolved[candidate.Id] = [found];
                continue;
            }

            var row = rowFor(candidate.Id);
            row.ResolveAttemptedAtUtc = now;
            row.UpdatedAtUtc = now;
        }

        return linked;
    }

    private static readonly System.Linq.Expressions.Expression<Func<SongMetadata, Candidate>> AsCandidate =
        s => new Candidate(
            s.Id, s.LikedAtUtc != null, s.SpotifyId, s.Isrc,
            s.DuplicateOfId != null && s.DuplicateFlaggedBy == DuplicateFlagOwner.Detection ? s.DuplicateOfId.Value : s.Id,
            s.DeletedAtUtc != null);

    /// <param name="Tracks">
    /// Every valid track linked to each song's recording: its own Spotify id first, then the tracks wishlist
    /// items downloaded into it, then the track its mirror row agreed as liked with the account, then the same for the rest of the
    /// recording, in song order. Songs with no link are left out.
    /// </param>
    /// <param name="RecordingOf">The recording a song belongs to; equal for songs of one recording.</param>
    /// <param name="CopiesOf">
    /// The songs audio proved to be copies of one another, leaving shared ISRCs out; equal for such songs.
    /// </param>
    private sealed record LinkedRecordings(
        Dictionary<int, List<string>> Tracks, Func<int, string> RecordingOf, Func<int, string> CopiesOf);

    private async Task<LinkedRecordings> LinkRecordingsAsync(
        Guid ownerId, string accountId, IReadOnlyCollection<Candidate> songs,
        Dictionary<int, SpotifyLikeMirror> rowBySong, CancellationToken ct)
    {
        // A recording is everything reachable through shared ISRCs, duplicate keepers and confirmed
        // duplicate links, so the songs are fetched until a round finds none it has not seen. Detection
        // keeps a confirmed link when the library builder holds the song's duplicate flag, so the links
        // are read as well as the flags.
        var recordings = new RecordingSets();
        var copies = new RecordingSets();
        var members = songs.ToDictionary(c => c.Id);
        var isrcs = new HashSet<string>(StringComparer.Ordinal);
        var keepers = new HashSet<int>();
        var found = songs.ToList();
        while (found.Count > 0)
        {
            foreach (var song in found)
            {
                members[song.Id] = song;
                recordings.Join(song);
                copies.Join(song, byIsrc: false);
                if (NormalizedIsrc(song.Isrc) is { } isrc)
                    isrcs.Add(isrc);
                keepers.Add(song.Id);
                keepers.Add(song.Keeper);
            }

            var foundIds = found.Select(f => f.Id).ToList();
            var confirmed = await db.SongDuplicateLinks.IgnoreQueryFilters().AsNoTracking()
                .Where(l => l.OwnerUserId == ownerId
                    && l.Status == DuplicateLinkStatus.Active
                    && l.Confidence == DuplicateConfidence.Confirmed
                    && (foundIds.Contains(l.SongIdLow) || foundIds.Contains(l.SongIdHigh)))
                .Select(l => new { l.SongIdLow, l.SongIdHigh })
                .ToListAsync(ct);
            foreach (var link in confirmed)
            {
                recordings.Link(link.SongIdLow, link.SongIdHigh);
                copies.Link(link.SongIdLow, link.SongIdHigh);
            }
            var linkedIds = confirmed.SelectMany(l => new[] { l.SongIdLow, l.SongIdHigh }).Distinct().ToList();

            var isrcList = isrcs.ToList();
            var keeperList = keepers.ToList();
            var known = members.Keys.ToList();
            found = await db.Songs.IgnoreQueryFilters().AsNoTracking()
                .OnlyLibraryOwner()
                .Where(s => !known.Contains(s.Id)
                    && ((s.Isrc != null && isrcList.Contains(s.Isrc.Trim().ToUpper()))
                        || keeperList.Contains(s.Id)
                        || linkedIds.Contains(s.Id)
                        || (s.DuplicateOfId != null && s.DuplicateFlaggedBy == DuplicateFlagOwner.Detection
                            && keeperList.Contains(s.DuplicateOfId.Value))))
                .Select(AsCandidate)
                .ToListAsync(ct);
        }

        var memberIds = members.Keys.ToList();
        var downloaded = await db.WishlistItems.IgnoreQueryFilters().AsNoTracking()
            .Where(w => w.OwnerUserId == ownerId
                && w.Status == WishlistItemStatus.Downloaded
                && w.DownloadedSongId != null && memberIds.Contains(w.DownloadedSongId.Value)
                && w.SpotifyTrackId != null)
            .Select(w => new { SongId = w.DownloadedSongId!.Value, TrackId = w.SpotifyTrackId! })
            .ToListAsync(ct);

        var direct = members.Values.ToDictionary(m => m.Id, m => new List<string?> { m.SpotifyId });
        foreach (var link in downloaded)
            direct[link.SongId].Add(link.TrackId);
        foreach (var member in members.Values)
        {
            // Only a track this account holds as liked for the song: a refused save leaves its target on
            // the row, and a row about another account names a track picked for that account.
            if (rowBySong.GetValueOrDefault(member.Id) is { } row && row.BaseFor(accountId) == true)
                direct[member.Id].Add(row.SpotifyTrackId);
        }
        var named = direct.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        foreach (var member in members.Values.Where(m => m.Deleted))
            direct[member.Id].Clear();
        var membersByRecording = members.Values
            .OrderBy(m => m.Id)
            .GroupBy(m => recordings.Of(m.Id))
            .ToDictionary(g => g.Key, g => g.ToList());
        List<string> TracksOf(IEnumerable<Candidate> songsOfRecording) =>
            songsOfRecording.SelectMany(m => direct[m.Id]).Select(ValidTrackId).OfType<string>()
                .Distinct(StringComparer.Ordinal).ToList();
        var tracksByRecording = membersByRecording.ToDictionary(kv => kv.Key, kv => TracksOf(kv.Value));

        // The owner said these two songs are not duplicates, so neither lends the other a track, whatever
        // else joins them: a shared ISRC can be a bad tag. That holds for each one's copies proven by audio
        // too, and a third song does not pass such a track on once it has been liked as it.
        var dismissed = await db.SongDuplicateLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.OwnerUserId == ownerId
                && l.Status == DuplicateLinkStatus.Dismissed
                && memberIds.Contains(l.SongIdLow) && memberIds.Contains(l.SongIdHigh))
            .Select(l => new { l.SongIdLow, l.SongIdHigh })
            .ToListAsync(ct);
        var apart = dismissed
            .SelectMany(l => new[]
            {
                (Copies: copies.Of(l.SongIdLow), Other: copies.Of(l.SongIdHigh)),
                (Copies: copies.Of(l.SongIdHigh), Other: copies.Of(l.SongIdLow)),
            })
            .ToLookup(p => p.Copies, p => p.Other, StringComparer.Ordinal);

        var linked = new Dictionary<int, List<string>>();
        foreach (var song in songs)
        {
            var recording = recordings.Of(song.Id);
            var notDuplicates = apart[copies.Of(song.Id)].ToHashSet(StringComparer.Ordinal);
            var recordingTracks = tracksByRecording[recording];
            if (notDuplicates.Count > 0)
            {
                var isDismissed = membersByRecording[recording].ToLookup(m => notDuplicates.Contains(copies.Of(m.Id)));
                var theirs = isDismissed[true].SelectMany(m => named[m.Id])
                    .Select(ValidTrackId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                recordingTracks = TracksOf(isDismissed[false]).Where(t => !theirs.Contains(t)).ToList();
            }
            var tracks = direct[song.Id]
                .Concat(recordingTracks)
                .Select(ValidTrackId)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (tracks.Count > 0)
                linked[song.Id] = tracks;
        }

        return new LinkedRecordings(linked, recordings.Of, copies.Of);
    }

    /// <summary>Songs joined into recordings by shared ISRC and duplicate keeper (a union-find).</summary>
    private sealed class RecordingSets
    {
        private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);

        public void Join(Candidate song, bool byIsrc = true)
        {
            var key = $"song:{song.Id}";
            Union(key, $"keeper:{song.Id}");
            Union(key, $"keeper:{song.Keeper}");
            if (byIsrc && NormalizedIsrc(song.Isrc) is { } isrc)
                Union(key, $"isrc:{isrc}");
        }

        public void Link(int songId, int otherSongId) => Union($"song:{songId}", $"song:{otherSongId}");

        public string Of(int songId) => Find($"song:{songId}");

        private string Find(string key)
        {
            while (_parent.TryGetValue(key, out var parent) && parent != key)
                key = _parent[key] = _parent.GetValueOrDefault(parent, parent);
            return key;
        }

        private void Union(string a, string b)
        {
            var (rootA, rootB) = (Find(a), Find(b));
            if (rootA != rootB)
                _parent[rootA] = rootB;
        }
    }

    /// <summary>
    /// Records each song already in Liked Songs as the first of its tracks Spotify holds, and saves the
    /// first track of each song that has none there. Returns the track each song now stands for.
    /// </summary>
    private async Task<Dictionary<int, string>> SaveAsync(
        ISpotifyLibraryWriter library, LinkedRecordings linked, Func<int, SpotifyLikeMirror> rowFor,
        DateTime now, Counts counts, CancellationToken ct)
    {
        var tracks = linked.Tracks;
        var saved = new HashSet<string>(StringComparer.Ordinal);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new Dictionary<int, string>();
        try
        {
            await InBatchesAsync(
                tracks.Values.SelectMany(t => t).Distinct(StringComparer.Ordinal).ToList(),
                async trackIds =>
                {
                    var answers = await library.ContainsAsync(trackIds, ct);
                    for (var i = 0; i < trackIds.Length; i++)
                    {
                        asked.Add(trackIds[i]);
                        if (answers[i])
                            saved.Add(trackIds[i]);
                    }
                },
                ct);
        }
        finally
        {
            // Recorded even when a later batch fails, so a rate limit there cannot hold every adoption back.
            foreach (var (songId, songTracks) in tracks)
            {
                if (songTracks.FirstOrDefault(saved.Contains) is not { } held)
                    continue;
                rowFor(songId).Agree(library.AccountId, held, liked: true, DateTime.UtcNow);
                resolved[songId] = held;
                counts.Adopted++;
            }
        }

        // Spotify rejected the question about one of a song's tracks, so the song might be held as it.
        var toWrite = tracks
            .Where(kv => !resolved.ContainsKey(kv.Key) && kv.Value.All(asked.Contains))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        // A song takes a track already saved this sweep before another. A track Spotify refuses to save is
        // passed over for the next in the same sweep, so one refused release cannot hold back the copies
        // sharing it.
        var refused = new HashSet<string>(StringComparer.Ordinal);
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        while (toWrite.Count > 0)
        {
            var rowsByTrack = new Dictionary<string, List<SpotifyLikeMirror>>(StringComparer.Ordinal);
            var targetOf = new Dictionary<int, string>();
            var unsaved = toWrite
                .Select(kv => (SongId: kv.Key, Usable: kv.Value.Where(t => !refused.Contains(t)).ToList()))
                .Where(song => song.Usable.Count > 0)
                .GroupBy(song => linked.RecordingOf(song.SongId));
            foreach (var recording in unsaved)
                foreach (var (songId, target) in PickTargets(
                    recording.ToDictionary(song => song.SongId, song => song.Usable), linked.CopiesOf, accepted))
                {
                    resolved[songId] = target;
                    if (accepted.Contains(target))
                    {
                        rowFor(songId).Agree(library.AccountId, target, liked: true, DateTime.UtcNow);
                        counts.Saved++;
                        continue;
                    }

                    targetOf[songId] = target;
                    if (!rowsByTrack.TryGetValue(target, out var sameTrack))
                        rowsByTrack[target] = sameTrack = [];
                    sameTrack.Add(rowFor(songId));
                }

            var refusedNow = new HashSet<string>(StringComparer.Ordinal);
            counts.Saved += await WriteAsync(
                library, liked: true, rowsByTrack.Keys.ToList(), rowsByTrack, now, ct, refused: t => refusedNow.Add(t));
            refused.UnionWith(refusedNow);
            accepted.UnionWith(rowsByTrack.Keys.Where(t => !refusedNow.Contains(t)));
            toWrite = toWrite
                .Where(kv => targetOf.TryGetValue(kv.Key, out var target) && refusedNow.Contains(target))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        return resolved;
    }

    /// <summary>
    /// The track each song of one recording saves: the track most of the songs left can take, the earliest
    /// on a tie, until every song has one. Songs of a recording can all take every track of it, so they save
    /// one track between them. Only a dismissal, which keeps a song from taking the other song's tracks, can
    /// leave them with no track in common, and then each part saves its own. Copies proven by audio pick as
    /// one, from the tracks all of them can take, so a dismissal splits them only when they share none.
    /// A track already saved this sweep comes first, for copies that can all take it.
    /// </summary>
    private static IEnumerable<(int SongId, string Target)> PickTargets(
        Dictionary<int, List<string>> usableBySong, Func<int, string> copiesOf, IReadOnlySet<string> saved)
    {
        var units = new List<(int[] Songs, List<string> Usable)>();
        foreach (var copies in usableBySong.GroupBy(kv => copiesOf(kv.Key)))
        {
            var shared = copies.Skip(1).Aggregate(
                copies.First().Value.AsEnumerable(), (common, song) => common.Intersect(song.Value, StringComparer.Ordinal))
                .ToList();
            if (shared.Count > 0)
                units.Add(([.. copies.Select(kv => kv.Key)], shared));
            else
                units.AddRange(copies.Select(kv => (new[] { kv.Key }, kv.Value)));
        }

        foreach (var unit in units.ToList())
        {
            if (unit.Usable.FirstOrDefault(saved.Contains) is not { } savedThisSweep)
                continue;
            units.Remove(unit);
            foreach (var songId in unit.Songs)
                yield return (songId, savedThisSweep);
        }

        while (units.Count > 0)
        {
            var target = units.SelectMany(u => u.Usable).Distinct(StringComparer.Ordinal)
                .MaxBy(t => units.Where(u => u.Usable.Contains(t)).Sum(u => u.Songs.Length))!;
            foreach (var unit in units.Where(u => u.Usable.Contains(target)).ToList())
            {
                units.Remove(unit);
                foreach (var songId in unit.Songs)
                    yield return (songId, target);
            }
        }
    }

    private async Task RemoveAsync(
        Guid ownerId, ISpotifyLibraryWriter library, List<Candidate> toRemove, List<Candidate> liked,
        Dictionary<int, string> resolved, Dictionary<int, SpotifyLikeMirror> rowBySong, DateTime now, Counts counts,
        CancellationToken ct)
    {
        if (toRemove.Count == 0)
            return;

        // Every way a liked song can name a track: a copy whose own lookup failed this sweep still stands
        // for the track through its recording, which the song being unliked may share.
        var linked = await LinkRecordingsAsync(ownerId, library.AccountId, [.. liked, .. toRemove], rowBySong, ct);
        var likedRecordings = liked.Select(c => linked.RecordingOf(c.Id)).ToHashSet(StringComparer.Ordinal);
        var likedTracks = liked
            .SelectMany(c => linked.Tracks.GetValueOrDefault(c.Id, []).Concat(
            [
                resolved.GetValueOrDefault(c.Id),
                rowBySong.GetValueOrDefault(c.Id)?.SpotifyTrackId,
            ]))
            .Select(ValidTrackId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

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
                || likedRecordings.Contains(linked.RecordingOf(candidate.Id));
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
        IReadOnlyDictionary<string, List<SpotifyLikeMirror>> rowsByTrack, DateTime now, CancellationToken ct,
        Action<string>? refused = null)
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
                refused: trackId =>
                {
                    rowsByTrack[trackId].ForEach(row => row.Withdraw(DateTime.UtcNow));
                    refused?.Invoke(trackId);
                });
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
