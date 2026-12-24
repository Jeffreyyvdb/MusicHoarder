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

/// <summary>The caller's wishlist row that already asks for an imported track.</summary>
public sealed record ImportRequested(int Id, int? DownloadedSongId);

/// <summary>One distinct track of an upload, checked against the caller's library and wishlist.</summary>
public sealed class ImportTrack(ImportRow row)
{
    public ImportRow Row { get; } = row;
    public ImportSong? Song { get; set; }
    public ImportRequested? Requested { get; set; }

    /// <summary>A playlist line without an artist and a title can only ever match by its file name.</summary>
    public bool CanBeRequested => Row.Artist.Length > 0 && Row.Title.Length > 0;

    public bool IsAlreadyRequested => Song is null && Requested is not null;

    public bool IsNew => Song is null && Requested is null && CanBeRequested;

    public bool IsUnmatched => Song is null && Requested is null;
}

/// <summary>A named playlist of an upload, its tracks in the file's order.</summary>
public sealed record ImportPlaylistPlan(string Name, IReadOnlyList<ImportTrack> Tracks);

/// <param name="Playlists">Empty for a file that is a plain list of songs, or one playlist (named at import).</param>
public sealed record ImportPlan(
    ImportList List, IReadOnlyList<ImportTrack> Tracks, IReadOnlyList<ImportPlaylistPlan> Playlists, int DuplicateCount);

public sealed record ImportResult(
    IReadOnlyList<int> PlaylistIds, int InLibrary, int Requested, int AlreadyRequested, int LeftOut);

/// <summary>
/// Turns a parsed upload into what it does for one account: which tracks the library has, which are
/// already asked for, and which an import would ask for. <see cref="PlanAsync"/> writes nothing.
/// <para>
/// An import that asks for music makes each named list a source-backed playlist
/// (<see cref="WishlistSourceType.ImportedList"/>), which fills in as its songs arrive; one that does
/// not makes a plain playlist of the songs the library has. Either way, importing the same list again
/// adds only what is new.
/// </para>
/// </summary>
public sealed class ListImporter(
    MusicHoarderDbContext db,
    ICurrentUserAccessor currentUser,
    ILibraryScopeResolver scopeResolver,
    IM3uTrackMatcher m3uMatcher,
    IOptions<MusicEnricherOptions> options)
{
    // Two imports for one account never interleave, so a double submit adds nothing twice.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Imports = new();

    public async Task<IDisposable> LockAsync(CancellationToken ct)
    {
        var gate = Imports.GetOrAdd(currentUser.UserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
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
        var byName = new Dictionary<string, ImportTrack>(StringComparer.Ordinal);
        var bySong = new Dictionary<int, ImportTrack>();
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
            ImportTrack? track = null;
            if (row.SpotifyTrackId is { } spotifyId)
                bySpotifyId.TryGetValue(spotifyId, out track);
            if (track is null && name is not null)
                byName.TryGetValue(name, out track);

            if (track is null)
            {
                var fresh = new ImportTrack(row);
                fresh.Song = m3uMatches.TryGetValue(row.Index, out var m)
                    ? new ImportSong(m.SongId, m.Title, m.Artist, m.Album, m.DurationSeconds, m.MatchReason, library.IsOwn(m.SongId))
                    : library.Find(row, name);
                if (fresh.Song is { } song && bySong.TryGetValue(song.Id, out track))
                {
                    duplicates++;
                }
                else
                {
                    fresh.Requested = requests.Find(row, name);
                    if (fresh.Song is null && fresh.Requested?.DownloadedSongId is { } downloaded)
                        fresh.Song = library.ById(downloaded);
                    track = fresh;
                    tracks.Add(track);
                    if (track.Song is { } found)
                        bySong.TryAdd(found.Id, track);
                }
            }
            else
            {
                duplicates++;
            }

            if (row.SpotifyTrackId is { } id)
                bySpotifyId.TryAdd(id, track);
            if (name is not null)
                byName.TryAdd(name, track);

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
    /// Writes what <paramref name="plan"/> says. With <paramref name="request"/>, asks for as many of the
    /// missing tracks as the request quota has room for; without it, only makes playlists of what the
    /// library has. Call under <see cref="LockAsync"/>, with a plan made under it.
    /// </summary>
    public async Task<ImportResult> ImportAsync(ImportPlan plan, string? name, bool request, CancellationToken ct)
    {
        var ownerId = currentUser.UserId;
        var lists = plan.List.IsOnePlaylist
            ? [new ImportPlaylistPlan(
                ImportLists.Clean(name, ImportLists.MaxPlaylistNameLength) ?? plan.List.SuggestedName ?? "Imported Playlist",
                plan.Tracks)]
            : plan.Playlists;

        var inLibrary = plan.Tracks.Count(t => t.Song is not null);
        var alreadyRequested = plan.Tracks.Count(t => t.IsAlreadyRequested);
        if (!request)
        {
            var made = await AddNativePlaylistsAsync(ownerId, lists, ct);
            return new ImportResult(made, inLibrary, 0, 0, 0);
        }

        var now = DateTime.UtcNow;
        var targets = new List<(ImportPlaylistPlan Plan, WishlistSource Source, Playlist Playlist)>();
        foreach (var list in lists)
        {
            var (source, playlist) = await SourcePlaylistAsync(ownerId, list.Name, now, ct);
            targets.Add((list, source, playlist));
        }

        var missing = plan.Tracks.Where(t => t.IsNew).ToList();
        var items = new Dictionary<ImportTrack, WishlistItem>();
        int leftOut;
        using (var admission = await MemberQuotas.AdmitRequestsAsync(db, options.Value, QuotaHolder.Of(currentUser), ct))
        {
            var admitted = missing.Take(admission.Room.Remaining).ToList();
            leftOut = missing.Count - admitted.Count;
            foreach (var track in admitted)
                items[track] = NewItem(ownerId, track.Row, now);

            // A song the library has needs a row too, to hold its place on a playlist that fills in.
            foreach (var (list, source, _) in targets)
            {
                foreach (var track in list.Tracks)
                {
                    if (track.Requested is null && !items.ContainsKey(track) && track.Song is { IsOwn: true } song)
                        items[track] = OwnedItem(ownerId, track.Row, song.Id, now);
                    if (items.TryGetValue(track, out var item))
                        item.WishlistSource ??= source;
                }
            }

            db.WishlistItems.AddRange(items.Values);
            await db.SaveChangesAsync(ct);
        }

        foreach (var (list, source, playlist) in targets)
        {
            var itemIds = list.Tracks
                .Select(t => items.TryGetValue(t, out var item) ? item.Id : t.Requested?.Id)
                .OfType<int>()
                .ToList();
            var kept = await db.WishlistSourceTracks
                .IgnoreQueryFilters()
                .Where(t => t.WishlistSourceId == source.Id)
                .OrderBy(t => t.Position)
                .Select(t => t.WishlistItemId)
                .ToListAsync(ct);
            await WishlistSourceTracks.RecordAsync(db, source, [.. itemIds, .. kept], ct);

            // Songs no row will ever point at: shared with the caller, or asked for by a row that got no song.
            Append(playlist, list.Tracks
                .Where(t => t.Song is { } song && !items.ContainsKey(t)
                    && (t.Requested is null ? !song.IsOwn : t.Requested.DownloadedSongId is null))
                .Select(t => t.Song!.Id), now);
        }
        await db.SaveChangesAsync(ct);

        return new ImportResult(
            [.. targets.Select(t => t.Playlist.Id)],
            inLibrary,
            missing.Count - leftOut,
            alreadyRequested,
            leftOut);
    }

    private async Task<List<int>> AddNativePlaylistsAsync(
        Guid ownerId, IReadOnlyList<ImportPlaylistPlan> lists, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var made = new List<Playlist>();
        foreach (var list in lists)
        {
            var songIds = list.Tracks.Where(t => t.Song is not null).Select(t => t.Song!.Id).ToList();
            if (songIds.Count == 0)
                continue;

            var playlist = await db.Playlists
                .Include(p => p.Entries)
                .Where(p => p.WishlistSourceId == null && p.Name == list.Name)
                .OrderBy(p => p.Id)
                .FirstOrDefaultAsync(ct);
            if (playlist is null)
            {
                playlist = NewPlaylist(ownerId, list.Name, now);
                db.Playlists.Add(playlist);
            }
            Append(playlist, songIds, now);
            made.Add(playlist);
        }
        await db.SaveChangesAsync(ct);
        return [.. made.Select(p => p.Id)];
    }

    private async Task<(WishlistSource, Playlist)> SourcePlaylistAsync(
        Guid ownerId, string name, DateTime now, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())));
        var source = await db.WishlistSources.FirstOrDefaultAsync(
            s => s.SourceType == WishlistSourceType.ImportedList && s.ImportKey == key, ct);
        Playlist? playlist = null;
        if (source is null)
        {
            source = new WishlistSource
            {
                OwnerUserId = ownerId,
                SourceType = WishlistSourceType.ImportedList,
                ImportKey = key,
                Name = name,
                CreatedAtUtc = now,
                TracksRecordedAtUtc = now,
            };
            db.WishlistSources.Add(source);
        }
        else
        {
            playlist = await db.Playlists.Include(p => p.Entries).FirstOrDefaultAsync(p => p.WishlistSourceId == source.Id, ct);
        }

        if (playlist is null)
        {
            playlist = NewPlaylist(ownerId, source.Name, now);
            playlist.WishlistSource = source;
            db.Playlists.Add(playlist);
        }
        return (source, playlist);
    }

    private static Playlist NewPlaylist(Guid ownerId, string name, DateTime now) => new()
    {
        OwnerUserId = ownerId,
        Name = name,
        ExportToLibrary = true,
        CreatedAtUtc = now,
        UpdatedAtUtc = now,
    };

    private static void Append(Playlist playlist, IEnumerable<int> songIds, DateTime now)
    {
        var present = playlist.Entries.Select(e => e.SongId).ToHashSet();
        var position = playlist.Entries.Count == 0 ? 0 : playlist.Entries.Max(e => e.Position) + 1;
        foreach (var songId in songIds)
        {
            if (!present.Add(songId))
                continue;
            playlist.Entries.Add(new PlaylistEntry { SongId = songId, Position = position++, AddedAtUtc = now });
            playlist.UpdatedAtUtc = now;
        }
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

    private static WishlistItem OwnedItem(Guid ownerId, ImportRow row, int songId, DateTime now)
    {
        var item = NewItem(ownerId, row, now);
        item.Status = WishlistItemStatus.SkippedOwned;
        item.DownloadedSongId = songId;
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
        private readonly Dictionary<string, ImportRequested> _byName = new(StringComparer.Ordinal);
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
                var item = new ImportRequested(w.Id, w.DownloadedSongId);
                if (w.SpotifyTrackId is not null)
                    index._bySpotifyId.TryAdd(w.SpotifyTrackId, item);
                if (TrackName(w.Artist, w.Title) is { } name)
                    index._byName.TryAdd(name, item);
                if (ProviderIdentity.NormalizeIsrc(w.Isrc) is { Length: > 0 } isrc)
                    index._byIsrc.TryAdd((isrc, SpotifyTrackLibraryMatcher.VersionedTitle(w.Title)), item);
            }
            return index;
        }

        public ImportRequested? Find(ImportRow row, string? name) =>
            (row.SpotifyTrackId is { } id ? _bySpotifyId.GetValueOrDefault(id) : null)
            ?? (row.Isrc is { } isrc ? _byIsrc.GetValueOrDefault((isrc, SpotifyTrackLibraryMatcher.VersionedTitle(row.Title))) : null)
            ?? (name is not null ? _byName.GetValueOrDefault(name) : null);
    }
}
