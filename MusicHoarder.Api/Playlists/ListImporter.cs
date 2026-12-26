using MusicHoarder.Api.Common;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Download;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Metadata;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Wishlist;

namespace MusicHoarder.Api.Playlists;

/// <summary>A library song an imported track turned out to be.</summary>
/// <param name="IsOwn">The caller's own song, not one shared with them.</param>
public sealed record ImportSong(
    int Id, string Title, string Artist, string? Album, int? DurationSeconds, string MatchReason, bool IsOwn);

/// <summary>The identifiers a list, a library or a wishlist gives a recording. Either may be missing.</summary>
public readonly record struct RecordingIds(string? SpotifyTrackId, string? Isrc)
{
    /// <summary>
    /// Whether two things of the same name can be one recording. One recording can have several Spotify
    /// ids, so an ISRC on both sides decides alone.
    /// </summary>
    public bool Fits(RecordingIds other) => Isrc is not null && other.Isrc is not null
        ? Isrc == other.Isrc
        : SpotifyTrackId is null || other.SpotifyTrackId is null || SpotifyTrackId == other.SpotifyTrackId;

    public RecordingIds Or(RecordingIds other) => new(SpotifyTrackId ?? other.SpotifyTrackId, Isrc ?? other.Isrc);
}

/// <summary>The caller's wishlist row that already asks for an imported track.</summary>
public sealed record ImportRequested(int Id, int? DownloadedSongId, RecordingIds Ids);

/// <summary>One distinct track of an upload, checked against the caller's library and wishlist.</summary>
public sealed class ImportTrack(ImportRow row)
{
    public ImportRow Row { get; private set; } = row;
    public ImportSong? Song { get; set; }
    public ImportRequested? Requested { get; set; }

    /// <summary>A playlist line without an artist and a title can only ever match by its file name.</summary>
    public bool CanBeRequested => Row.Artist.Length > 0 && Row.Title.Length > 0;

    public bool IsAlreadyRequested => Song is null && Requested is not null;

    public bool IsNew => Song is null && Requested is null && CanBeRequested;

    public bool IsUnmatched => Song is null && Requested is null;

    /// <summary>
    /// Takes on the identifiers a repeat of this track names, so its request tells it apart from another
    /// recording of the name later on.
    /// </summary>
    public void Learn(RecordingIds ids) =>
        Row = Row with { SpotifyTrackId = Row.SpotifyTrackId ?? ids.SpotifyTrackId, Isrc = Row.Isrc ?? ids.Isrc };
}

/// <summary>A named playlist of an upload, its tracks in the file's order.</summary>
public sealed record ImportPlaylistPlan(string Name, IReadOnlyList<ImportTrack> Tracks);

/// <param name="Playlists">Empty for a file that is a plain list of songs, or one playlist (named at import).</param>
public sealed record ImportPlan(
    ImportList List, IReadOnlyList<ImportTrack> Tracks, IReadOnlyList<ImportPlaylistPlan> Playlists, int DuplicateCount);

/// <param name="PlaylistIds">The playlists it made or added to.</param>
/// <param name="CreatedPlaylists">How many of those are new.</param>
public sealed record ImportResult(
    IReadOnlyList<int> PlaylistIds, int CreatedPlaylists, int InLibrary, int Requested, int AlreadyRequested, int LeftOut);

/// <summary>
/// Turns a parsed upload into what it does for one account: which tracks the library has, which are
/// already asked for, and which an import would ask for. <see cref="PlanAsync"/> writes nothing.
/// <para>
/// An import that asks for music makes each named list a source-backed playlist
/// (<see cref="WishlistSourceType.ImportedList"/>), which fills in as its songs arrive; importing the
/// same list again adds what is new to it. One that does not makes a new plain playlist of the songs the
/// library has, every time.
/// </para>
/// </summary>
public sealed class ListImporter(
    MusicHoarderDbContext db,
    ICurrentUserAccessor currentUser,
    ILibraryScopeResolver scopeResolver,
    IM3uTrackMatcher m3uMatcher,
    IOptions<MusicEnricherOptions> options)
{
    private const int QueryBatchSize = 1000;

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Imports = new();

    // One row the running import made, if any.
    private WishlistItem? _madeItem;
    private Playlist? _madePlaylist;

    /// <summary>
    /// Held from reading a file to answering for it, so one account has one file in memory at a time and
    /// a double submit adds nothing twice.
    /// </summary>
    public Task<IDisposable> LockAsync(CancellationToken ct) => LockAsync(currentUser.UserId, ct);

    /// <summary>For anything else that changes the tracks of an account's imported lists.</summary>
    public static async Task<IDisposable> LockAsync(Guid accountId, CancellationToken ct)
    {
        var gate = Imports.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new SemaphoreRelease(gate);
    }

    public async Task<QuotaRoom> RequestRoomAsync(CancellationToken ct) =>
        await MemberQuotas.RequestsAsync(db, options.Value, QuotaHolder.Of(currentUser), ct);

    public async Task<ImportPlan> PlanAsync(ImportList list, IReadOnlySet<int>? excluded, CancellationToken ct)
    {
        var library = await LibraryIndex.LoadAsync(db, scopeResolver, ct);
        var requests = await RequestIndex.LoadAsync(db, currentUser.UserId, ct);

        var m3uEntries = list.Rows.Select(r => r.M3u).OfType<ParsedM3uEntry>().ToList();
        var m3uMatches = new Dictionary<int, M3uMatchedTrack>();
        var repeats = new HashSet<int>();
        if (m3uEntries.Count > 0)
        {
            var matched = await m3uMatcher.MatchAsync(db, scopeResolver, m3uEntries, ct);
            m3uMatches = matched.Matched.ToDictionary(m => m.SourceIndex);
            repeats.UnionWith(matched.Repeats);
        }

        var tracks = new List<ImportTrack>();
        var bySpotifyId = new Dictionary<string, ImportTrack>(StringComparer.Ordinal);
        var byName = new NameIndex<ImportTrack>();
        var bySong = new Dictionary<int, ImportTrack>();
        var byRequest = new Dictionary<int, ImportTrack>();
        var playlists = new Dictionary<string, (string Name, List<ImportTrack> Tracks, HashSet<ImportTrack> Seen)>(
            StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;

        foreach (var row in list.Rows)
        {
            if (repeats.Contains(row.Index))
            {
                duplicates++;
                continue;
            }

            var name = TrackName(row.Artist, row.Title);
            var ids = new RecordingIds(row.SpotifyTrackId, row.Isrc);
            // A line found by its file is that file's song, whatever other line has the same name.
            m3uMatches.TryGetValue(row.Index, out var m);
            ImportTrack? track = null;
            if (m is null)
            {
                if (row.SpotifyTrackId is { } spotifyId)
                    bySpotifyId.TryGetValue(spotifyId, out track);
                track ??= byName.Find(name, ids);
            }

            if (track is null)
            {
                var fresh = new ImportTrack(row)
                {
                    Song = m is not null
                        ? new ImportSong(m.SongId, m.Title, m.Artist, m.Album, m.DurationSeconds, m.MatchReason, library.IsOwn(m.SongId))
                        : library.Find(row, name),
                };
                fresh.Requested = (fresh.Song is { } own ? requests.ForSong(own.Id) : null) ?? requests.Find(row, name, ids);

                if (fresh.Song is { } song)
                    bySong.TryGetValue(song.Id, out track);
                else if (fresh.Requested is { } asked)
                    byRequest.TryGetValue(asked.Id, out track);

                if (track is null)
                {
                    // One request stands for one track: another song of the same name gets its own row.
                    if (fresh.Requested is { } request && !byRequest.TryAdd(request.Id, fresh))
                        fresh.Requested = null;
                    if (fresh.Song is null && fresh.Requested?.DownloadedSongId is { } downloaded)
                        fresh.Song = library.ById(downloaded);
                    if (fresh.Song is { } found)
                        bySong.TryAdd(found.Id, fresh);
                    if (fresh.Requested is { } known)
                        ids = ids.Or(known.Ids);
                    track = fresh;
                    tracks.Add(track);
                }
                else
                {
                    duplicates++;
                }
            }
            else
            {
                duplicates++;
                // Unless another request has that Spotify id already: an account asks for one only once.
                if (row.SpotifyTrackId is null || !requests.HasSpotifyId(row.SpotifyTrackId))
                    track.Learn(ids);
            }

            if (row.SpotifyTrackId is { } id)
                bySpotifyId.TryAdd(id, track);
            if (byName.Find(name, ids) is null)
                byName.Add(name, ids, track);

            if (row.Playlist is { } playlist)
            {
                if (!playlists.TryGetValue(playlist, out var entry))
                    playlists[playlist] = entry = (playlist, [], []);
                if (entry.Seen.Add(track))
                    entry.Tracks.Add(track);
            }
        }

        // Left out after matching, so a repeat of a deselected row does not bring its song back.
        if (excluded is { Count: > 0 })
        {
            tracks.RemoveAll(t => excluded.Contains(t.Row.Index));
            foreach (var playlist in playlists.Values)
                playlist.Tracks.RemoveAll(t => excluded.Contains(t.Row.Index));
        }

        return new ImportPlan(
            list,
            tracks,
            [.. playlists.Values.Select(p => new ImportPlaylistPlan(p.Name, p.Tracks))],
            // A song on two playlists is one song, not a repeat in the file.
            playlists.Count > 1 ? 0 : duplicates);
    }

    /// <summary>
    /// Plans <paramref name="list"/> and writes the plan, all of it or nothing. With
    /// <paramref name="request"/>, asks for as many of the missing tracks as the request quota has room
    /// for; without it, only makes playlists of what the library has. Null when the list gives neither
    /// anything to do. Call under <see cref="LockAsync"/>.
    /// </summary>
    public async Task<ImportResult?> ImportAsync(
        ImportList list, IReadOnlySet<int> excluded, string? name, bool request, CancellationToken ct)
    {
        // In this order everywhere: the account's claims, then its quota. Both are held past the commit.
        using var claim = request ? await WishlistDownloadProcessor.LockClaimsAsync(currentUser.UserId, ct) : null;
        using var admission = request
            ? await MemberQuotas.AdmitRequestsAsync(db, options.Value, QuotaHolder.Of(currentUser), ct)
            : null;

        if (!db.Database.IsRelational())
            return await PlanAndWriteAsync();

        // Run again when the connection drops, so the plan is made inside. When it drops at the commit, a
        // first row it made tells whether that went through: a second run would ask for the quota's worth again.
        return await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
            _ => PlanAndWriteAsync(), _ => WasSavedAsync(), ct);

        async Task<bool> WasSavedAsync()
        {
            return (_madeItem is { } item && await db.WishlistItems.AsNoTracking().AnyAsync(w => w.Id == item.Id, ct))
                || (_madePlaylist is { } playlist && await db.Playlists.AsNoTracking().AnyAsync(p => p.Id == playlist.Id, ct));
        }

        async Task<ImportResult?> PlanAndWriteAsync()
        {
            db.ChangeTracker.Clear();
            (_madeItem, _madePlaylist) = (null, null);
            var plan = await PlanAsync(list, excluded, ct);
            var lists = list.IsOnePlaylist
                ? [new ImportPlaylistPlan(
                    ImportLists.Clean(name, ImportLists.MaxPlaylistNameLength) ?? list.SuggestedName ?? "Imported Playlist",
                    plan.Tracks)]
                : plan.Playlists;

            if (admission is not null)
                return plan.Tracks.Any(t => t.Song is not null || t.Requested is not null || t.CanBeRequested)
                    ? await RequestAsync(plan, lists, admission.Room, ct)
                    : null;

            var made = await AddNativePlaylistsAsync(lists, ct);
            return made.Count == 0
                ? null
                : new ImportResult(made, made.Count, plan.Tracks.Count(t => t.Song is not null), 0, 0, 0);
        }
    }

    private async Task<ImportResult> RequestAsync(
        ImportPlan plan, IReadOnlyList<ImportPlaylistPlan> lists, QuotaRoom room, CancellationToken ct)
    {
        var ownerId = currentUser.UserId;
        var now = DateTime.UtcNow;
        var missing = plan.Tracks.Where(t => t.IsNew).ToList();
        var items = missing.Take(room.Remaining).ToDictionary(t => t, t => NewItem(ownerId, t.Row, now));
        var requested = items.Count;
        var linked = await LinkOwnedAsync(plan, now, ct);

        var eligible = lists
            // A list the quota leaves out whole is made when the file is imported again.
            .Where(list => list.Tracks.Any(t => t.Song is not null || t.Requested is not null || items.ContainsKey(t)))
            .Select(list => (List: list, ImportKey: ImportKeyFor(list.Name)))
            .ToList();

        var sourcesByKey = new Dictionary<string, WishlistSource>(StringComparer.Ordinal);
        foreach (var keyChunk in eligible.Select(e => e.ImportKey).Distinct(StringComparer.Ordinal).Chunk(QueryBatchSize))
        {
            var sources = await db.WishlistSources
                .Where(s => s.OwnerUserId == ownerId
                    && s.SourceType == WishlistSourceType.ImportedList
                    && s.ImportKey != null
                    && keyChunk.Contains(s.ImportKey))
                .ToListAsync(ct);
            foreach (var source in sources)
                sourcesByKey[source.ImportKey!] = source;
        }

        var existingSourceIds = sourcesByKey.Values.Select(s => s.Id).ToList();
        var playlistsBySource = new Dictionary<WishlistSource, Playlist>();
        if (existingSourceIds.Count > 0)
        {
            var sourcesById = sourcesByKey.Values.ToDictionary(s => s.Id);
            foreach (var idChunk in existingSourceIds.Chunk(QueryBatchSize))
            {
                var playlists = await db.Playlists
                    .Include(p => p.Entries)
                    .Where(p => p.OwnerUserId == ownerId
                        && p.WishlistSourceId != null
                        && idChunk.Contains(p.WishlistSourceId.Value))
                    .ToListAsync(ct);
                foreach (var playlist in playlists)
                {
                    if (playlist.WishlistSourceId is { } sourceId && sourcesById.TryGetValue(sourceId, out var source))
                        playlistsBySource[source] = playlist;
                }
            }
        }

        var targets = new List<(ImportPlaylistPlan List, WishlistSource Source, Playlist Playlist, bool Created, bool Changed)>(eligible.Count);
        foreach (var (list, key) in eligible)
        {
            if (!sourcesByKey.TryGetValue(key, out var source))
            {
                source = new WishlistSource
                {
                    OwnerUserId = ownerId,
                    SourceType = WishlistSourceType.ImportedList,
                    ImportKey = key,
                    Name = list.Name,
                    CreatedAtUtc = now,
                    TracksRecordedAtUtc = now,
                };
                db.WishlistSources.Add(source);
                sourcesByKey[key] = source;
            }

            if (!playlistsBySource.TryGetValue(source, out var playlist))
            {
                playlist = NewPlaylist(ownerId, source.Name, now);
                playlist.WishlistSource = source;
                db.Playlists.Add(playlist);
                playlistsBySource[source] = playlist;
            }

            foreach (var track in list.Tracks)
            {
                // A song the library has needs a row too, to hold its place on a playlist that fills in.
                if (track.Requested is null && track.Song is { IsOwn: true } song && !items.ContainsKey(track))
                    items[track] = OwnedItem(ownerId, track.Row, song, now);
                if (items.TryGetValue(track, out var item))
                    item.WishlistSource ??= source;
            }
            var appended = Append(playlist, list.Tracks.Where(PlaysSharedSong).Select(t => t.Song!.Id), now);
            var filledIn = list.Tracks.Any(t => t.Requested is { } r && linked.Contains(r.Id));
            targets.Add((list, source, playlist, db.Entry(playlist).State == EntityState.Added, appended || filledIn));
        }
        db.WishlistItems.AddRange(items.Values);
        _madeItem = items.Values.FirstOrDefault();
        await db.SaveChangesAsync(ct);

        var existingTracksBySource = new Dictionary<int, List<WishlistSourceTrack>>();
        if (existingSourceIds.Count > 0)
        {
            foreach (var idChunk in existingSourceIds.Chunk(QueryBatchSize))
            {
                var rows = await db.WishlistSourceTracks
                    .IgnoreQueryFilters()
                    .Where(t => idChunk.Contains(t.WishlistSourceId))
                    .OrderBy(t => t.WishlistSourceId)
                    .ThenBy(t => t.Position)
                    .ToListAsync(ct);
                foreach (var row in rows)
                {
                    if (!existingTracksBySource.TryGetValue(row.WishlistSourceId, out var sourceRows))
                        existingTracksBySource[row.WishlistSourceId] = sourceRows = [];
                    sourceRows.Add(row);
                }
            }
        }

        var changed = new List<int>();
        var anyTracksStaged = false;
        foreach (var (list, source, playlist, created, alreadyChanged) in targets)
        {
            var itemIds = list.Tracks
                .Where(t => !PlaysSharedSong(t))
                .Select(t => items.TryGetValue(t, out var item) ? item.Id : t.Requested?.Id)
                .OfType<int>()
                .ToList();
            if (!existingTracksBySource.TryGetValue(source.Id, out var existingRows))
                existingTracksBySource[source.Id] = existingRows = [];
            var kept = existingRows.Select(t => t.WishlistItemId).ToList();
            var recorded = WishlistSourceTracks.Stage(db, source, existingRows, [.. itemIds, .. kept]);
            anyTracksStaged |= recorded;
            if (created || alreadyChanged || recorded)
                changed.Add(playlist.Id);
        }
        if (anyTracksStaged)
            await db.SaveChangesAsync(ct);

        return new ImportResult(
            changed,
            targets.Count(t => t.Created),
            plan.Tracks.Count(t => t.Song is not null),
            requested,
            plan.Tracks.Count(t => t.IsAlreadyRequested),
            missing.Count - requested);
    }

    /// <summary>A song shared with the caller, which no wishlist row of theirs points at.</summary>
    private static bool PlaysSharedSong(ImportTrack track) =>
        track.Song is { IsOwn: false } && track.Requested?.DownloadedSongId is null;

    /// <summary>
    /// Settles the caller's requests for songs that are in their library by now, which would otherwise
    /// count as missing from the playlist. A download that is running links its own song.
    /// </summary>
    /// <returns>The requests it settled.</returns>
    private async Task<HashSet<int>> LinkOwnedAsync(ImportPlan plan, DateTime now, CancellationToken ct)
    {
        var songs = plan.Tracks
            .Where(t => t.Song is { IsOwn: true } && t.Requested is { DownloadedSongId: null })
            .ToDictionary(t => t.Requested!.Id, t => t.Song!.Id);
        if (songs.Count == 0)
            return [];

        var ids = songs.Keys.ToList();
        var items = await db.WishlistItems
            .Where(w => ids.Contains(w.Id) && w.DownloadedSongId == null && w.Status != WishlistItemStatus.Downloading)
            .ToListAsync(ct);
        foreach (var item in items)
        {
            item.Status = WishlistItemStatus.SkippedOwned;
            item.DownloadedSongId = songs[item.Id];
            item.UpdatedAtUtc = now;
        }
        return [.. items.Select(i => i.Id)];
    }

    private async Task<List<int>> AddNativePlaylistsAsync(IReadOnlyList<ImportPlaylistPlan> lists, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var made = new List<Playlist>();
        foreach (var list in lists)
        {
            var playlist = NewPlaylist(currentUser.UserId, list.Name, now);
            if (Append(playlist, list.Tracks.Where(t => t.Song is not null).Select(t => t.Song!.Id), now))
                made.Add(playlist);
        }
        db.Playlists.AddRange(made);
        _madePlaylist = made.FirstOrDefault();
        await db.SaveChangesAsync(ct);
        return [.. made.Select(p => p.Id)];
    }

    private static string ImportKeyFor(string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())));

    private static Playlist NewPlaylist(Guid ownerId, string name, DateTime now) => new()
    {
        OwnerUserId = ownerId,
        Name = name,
        ExportToLibrary = true,
        CreatedAtUtc = now,
        UpdatedAtUtc = now,
    };

    /// <summary>False when the playlist already had every song.</summary>
    private static bool Append(Playlist playlist, IEnumerable<int> songIds, DateTime now)
    {
        var present = playlist.Entries.Select(e => e.SongId).ToHashSet();
        var before = present.Count;
        var position = playlist.Entries.Count == 0 ? 0 : playlist.Entries.Max(e => e.Position) + 1;
        foreach (var songId in songIds)
        {
            if (!present.Add(songId))
                continue;
            playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = position++, AddedAtUtc = now });
            playlist.UpdatedAtUtc = now;
        }
        return present.Count > before;
    }

    private static WishlistItem NewItem(Guid ownerId, ImportRow row, DateTime now) => new()
    {
        OwnerUserId = ownerId,
        SpotifyTrackId = row.SpotifyTrackId,
        Title = row.Title,
        Artist = row.Artist,
        Album = row.Album,
        Isrc = row.Isrc,
        DurationMs = row.DurationMs,
        SpotifyAddedAtUtc = now,
        Status = WishlistItemStatus.Pending,
        CreatedAtUtc = now,
        UpdatedAtUtc = now,
    };

    private static WishlistItem OwnedItem(Guid ownerId, ImportRow row, ImportSong song, DateTime now)
    {
        // A playlist line can name only its file.
        var item = NewItem(ownerId, row with
        {
            Title = row.Title.Length > 0 ? row.Title : ImportLists.Clean(song.Title) ?? "",
            Artist = row.Artist.Length > 0 ? row.Artist : ImportLists.Clean(song.Artist) ?? "",
            Album = row.Album ?? ImportLists.Clean(song.Album),
        }, now);
        item.Status = WishlistItemStatus.SkippedOwned;
        item.DownloadedSongId = song.Id;
        // It was not saved anywhere just now; a date here would read as one.
        item.SpotifyAddedAtUtc = null;
        return item;
    }

    /// <summary>The lead artist and the title as they tell recordings apart; null without both.</summary>
    internal static string? TrackName(string? artist, string? title)
    {
        var lead = TitleNormalizer.NormalizeArtistKey(ArtistCreditNormalizer.GetPrimaryArtist(artist));
        var version = SpotifyTrackLibraryMatcher.VersionedTitle(title);
        return lead.Length == 0 || version.Length == 0 ? null : $"{lead}\0{version}";
    }

    /// <summary>What goes by a lead artist and a title. Things of one name are told apart by their identifiers.</summary>
    private sealed class NameIndex<T> where T : class
    {
        private readonly Dictionary<string, List<(RecordingIds Ids, T Value)>> _byName = new(StringComparer.Ordinal);

        public void Add(string? name, RecordingIds ids, T value)
        {
            if (name is null)
                return;
            if (!_byName.TryGetValue(name, out var same))
                _byName[name] = same = [];
            same.Add((ids, value));
        }

        /// <summary>
        /// The first of that name that <paramref name="ids"/> fit. It takes on the identifiers it lacked, so
        /// that a third recording with other ones no longer fits it.
        /// </summary>
        public T? Find(string? name, RecordingIds ids)
        {
            if (name is null || !_byName.TryGetValue(name, out var same))
                return null;
            var index = same.FindIndex(e => e.Ids.Fits(ids));
            if (index < 0)
                return null;
            same[index] = (same[index].Ids.Or(ids), same[index].Value);
            return same[index].Value;
        }
    }

    /// <summary>The songs the caller may play, keyed the ways an imported track can name one.</summary>
    private sealed class LibraryIndex
    {
        private readonly Dictionary<int, ImportSong> _byId = [];
        private readonly Dictionary<string, ImportSong> _bySpotifyId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ImportSong> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Isrc, string Title), ImportSong> _byIsrc = [];

        public static async Task<LibraryIndex> LoadAsync(
            MusicHoarderDbContext db, ILibraryScopeResolver scopeResolver, CancellationToken ct)
        {
            var index = new LibraryIndex();
            var scope = await scopeResolver.ResolveAsync(db, ct);
            // The caller's own songs first, so they win over a shared copy.
            foreach (var slice in scope.Slices.OrderByDescending(s => s.IsSelf))
            {
                var query = scope.SongsFor(db, slice).AsNoTracking();
                if (slice.IsSelf)
                    query = query.Where(s => !s.IsDuplicate);
                var songs = await query
                    .OrderBy(s => s.Id)
                    .Select(s => new { s.Id, s.Artist, s.AlbumArtist, s.Title, s.Album, s.Isrc, s.SpotifyId, s.DurationSeconds, s.FileName })
                    .ToListAsync(ct);
                foreach (var s in songs)
                {
                    var song = new ImportSong(
                        s.Id,
                        string.IsNullOrWhiteSpace(s.Title) ? s.FileName : s.Title,
                        s.Artist ?? s.AlbumArtist ?? "Unknown Artist",
                        s.Album, s.DurationSeconds, M3uMatchReasons.Metadata, slice.IsSelf);
                    index._byId.TryAdd(s.Id, song);
                    if (!string.IsNullOrWhiteSpace(s.SpotifyId))
                        index._bySpotifyId.TryAdd(s.SpotifyId, song);
                    if (TrackName(s.Artist, s.Title) is { } byArtist)
                        index._byName.TryAdd(byArtist, song);
                    if (TrackName(s.AlbumArtist, s.Title) is { } byAlbumArtist)
                        index._byName.TryAdd(byAlbumArtist, song);
                    if (ProviderIdentity.NormalizeIsrc(s.Isrc) is { Length: > 0 } isrc)
                        index._byIsrc.TryAdd((isrc, SpotifyTrackLibraryMatcher.VersionedTitle(s.Title)), song);
                }
            }
            return index;
        }

        public ImportSong? ById(int id) => _byId.GetValueOrDefault(id);

        public bool IsOwn(int id) => ById(id)?.IsOwn == true;

        public ImportSong? Find(ImportRow row, string? name) =>
            (row.SpotifyTrackId is { } id ? _bySpotifyId.GetValueOrDefault(id) : null)
            ?? (row.Isrc is { } isrc ? _byIsrc.GetValueOrDefault((isrc, SpotifyTrackLibraryMatcher.VersionedTitle(row.Title))) : null)
            ?? (name is not null ? _byName.GetValueOrDefault(name) : null);
    }

    /// <summary>The caller's wishlist, keyed the ways an imported track can be on it already.</summary>
    private sealed class RequestIndex
    {
        private readonly Dictionary<string, ImportRequested> _bySpotifyId = new(StringComparer.Ordinal);
        private readonly NameIndex<ImportRequested> _byName = new();
        private readonly Dictionary<int, ImportRequested> _bySong = [];
        private readonly Dictionary<(string Isrc, string Title), ImportRequested> _byIsrc = [];

        public static async Task<RequestIndex> LoadAsync(MusicHoarderDbContext db, Guid ownerId, CancellationToken ct)
        {
            var index = new RequestIndex();
            var items = await db.WishlistItems
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(w => w.OwnerUserId == ownerId)
                .OrderBy(w => w.Id)
                .Select(w => new { w.Id, w.SpotifyTrackId, w.Isrc, w.Artist, w.Title, w.DownloadedSongId })
                .ToListAsync(ct);
            foreach (var w in items)
            {
                var isrc = ProviderIdentity.NormalizeIsrc(w.Isrc) is { Length: > 0 } code ? code : null;
                var item = new ImportRequested(w.Id, w.DownloadedSongId, new RecordingIds(w.SpotifyTrackId, isrc));
                if (w.SpotifyTrackId is not null)
                    index._bySpotifyId.TryAdd(w.SpotifyTrackId, item);
                index._byName.Add(TrackName(w.Artist, w.Title), item.Ids, item);
                if (w.DownloadedSongId is { } songId)
                    index._bySong.TryAdd(songId, item);
                if (isrc is not null)
                    index._byIsrc.TryAdd((isrc, SpotifyTrackLibraryMatcher.VersionedTitle(w.Title)), item);
            }
            return index;
        }

        public bool HasSpotifyId(string id) => _bySpotifyId.ContainsKey(id);

        public ImportRequested? ForSong(int songId) => _bySong.GetValueOrDefault(songId);

        public ImportRequested? Find(ImportRow row, string? name, RecordingIds ids) =>
            (row.SpotifyTrackId is { } id ? _bySpotifyId.GetValueOrDefault(id) : null)
            ?? (row.Isrc is { } isrc ? _byIsrc.GetValueOrDefault((isrc, SpotifyTrackLibraryMatcher.VersionedTitle(row.Title))) : null)
            ?? _byName.Find(name, ids);
    }
}
