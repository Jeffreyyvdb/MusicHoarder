using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Downloads;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Subsonic;

public sealed record SubsonicTrack(
    int Id,
    string SubsonicId,
    string Title,
    string Artist,
    string AlbumArtist,
    string ArtistId,
    string Album,
    string AlbumId,
    int? TrackNumber,
    int? DiscNumber,
    int? Year,
    string? Genre,
    int DurationSeconds,
    long FileSizeBytes,
    int? Bitrate,
    string Suffix,
    string ContentType,
    bool HasCoverArt,
    string? CoverArtId,
    int PlayCount,
    DateTime? LikedAtUtc,
    DateTime? LastPlayedAtUtc,
    DateTime CreatedAtUtc,
    string? MusicBrainzRecordingId,
    string? MusicBrainzReleaseId);

public sealed record SubsonicAlbumView(
    string Id,
    string Name,
    string Artist,
    string ArtistId,
    string? CoverArtId,
    int? Year,
    string? Genre,
    int SongCount,
    int DurationSeconds,
    int PlayCount,
    DateTime CreatedAtUtc,
    DateTime? LastPlayedAtUtc,
    DateTime? StarredAtUtc,
    IReadOnlyList<SubsonicTrack> Songs);

public sealed record SubsonicArtistView(
    string Id,
    string Name,
    string? CoverArtId,
    int AlbumCount,
    IReadOnlyList<SubsonicAlbumView> Albums);

public sealed record SubsonicLibrarySnapshot(
    IReadOnlyList<SubsonicTrack> Tracks,
    IReadOnlyDictionary<int, SubsonicTrack> TracksById,
    IReadOnlyList<SubsonicAlbumView> Albums,
    IReadOnlyDictionary<string, SubsonicAlbumView> AlbumsById,
    IReadOnlyList<SubsonicArtistView> Artists,
    IReadOnlyDictionary<string, SubsonicArtistView> ArtistsById);

/// <summary>
/// Builds scoped OpenSubsonic views of tracks, albums, and artists strictly through
/// <see cref="ILibraryScopeResolver"/> so tenant filters, shared library grants, and
/// <see cref="UserSongState"/> overrides are honored on every browse and search endpoint.
/// </summary>
public sealed class SubsonicLibraryService(
    MusicHoarderDbContext db,
    ILibraryScopeResolver scopeResolver,
    ICurrentUserAccessor currentUser)
{
    public async Task<SubsonicLibrarySnapshot> LoadAsync(CancellationToken ct)
    {
        var scope = await scopeResolver.ResolveAsync(db, ct);
        var callerId = currentUser.UserId;

        var tracks = new List<SubsonicTrack>();
        var seenIds = new HashSet<int>();

        // Load per-user overrides for shared tracks once when the caller has granted slices.
        Dictionary<int, UserSongState>? userStates = null;
        if (scope.GrantedSlices.Count > 0 && callerId != Guid.Empty)
        {
            userStates = await db.UserSongStates
                .AsNoTracking()
                .Where(s => s.UserId == callerId)
                .ToDictionaryAsync(s => s.SongId, ct);
        }

        foreach (var slice in scope.Slices)
        {
            var isSelf = slice.IsSelf;
            var rows = await scope.SongsFor(db, slice)
                .AsNoTracking()
                .Where(s => s.DeletedAtUtc == null && !s.IsDuplicate)
                .OrderBy(s => s.Id)
                .Select(s => new RawSongRow(
                    s.Id,
                    s.FileName,
                    s.Title,
                    s.Artist,
                    s.AlbumArtist,
                    s.Album,
                    s.TrackNumber,
                    s.DiscNumber,
                    s.Year,
                    s.Genre,
                    s.DurationSeconds,
                    s.FileSizeBytes,
                    s.Bitrate,
                    s.Extension,
                    s.HasCoverArt,
                    isSelf ? s.PlayCount : 0,
                    isSelf ? s.LikedAtUtc : null,
                    isSelf ? s.LastPlayedAtUtc : null,
                    s.LibraryBuiltAtUtc ?? s.IndexedAtUtc,
                    s.MusicBrainzId,
                    s.MusicBrainzReleaseId))
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                if (!seenIds.Add(row.Id))
                    continue;

                var playCount = row.PlayCount;
                var likedAtUtc = row.LikedAtUtc;
                var lastPlayedAtUtc = row.LastPlayedAtUtc;

                if (!isSelf && userStates is not null && userStates.TryGetValue(row.Id, out var state))
                {
                    playCount = state.PlayCount;
                    likedAtUtc = state.LikedAtUtc;
                    lastPlayedAtUtc = state.LastPlayedAtUtc;
                }

                tracks.Add(ToTrack(row, playCount, likedAtUtc, lastPlayedAtUtc));
            }
        }

        return BuildSnapshot(tracks);
    }

    public async Task<SubsonicTrack?> LoadTrackAsync(int songId, CancellationToken ct)
    {
        var found = await scopeResolver.ResolveSongAsync(db, songId, ct);
        if (found is null)
            return null;

        var (song, slice) = found.Value;
        var playCount = slice.IsSelf ? song.PlayCount : 0;
        var likedAtUtc = slice.IsSelf ? song.LikedAtUtc : null;
        var lastPlayedAtUtc = slice.IsSelf ? song.LastPlayedAtUtc : null;

        if (!slice.IsSelf && currentUser.UserId != Guid.Empty)
        {
            var state = await db.UserSongStates
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.UserId == currentUser.UserId && s.SongId == songId, ct);
            if (state is not null)
            {
                playCount = state.PlayCount;
                likedAtUtc = state.LikedAtUtc;
                lastPlayedAtUtc = state.LastPlayedAtUtc;
            }
        }

        var row = new RawSongRow(
            song.Id,
            song.FileName,
            song.Title,
            song.Artist,
            song.AlbumArtist,
            song.Album,
            song.TrackNumber,
            song.DiscNumber,
            song.Year,
            song.Genre,
            song.DurationSeconds,
            song.FileSizeBytes,
            song.Bitrate,
            song.Extension,
            song.HasCoverArt,
            playCount,
            likedAtUtc,
            lastPlayedAtUtc,
            song.LibraryBuiltAtUtc ?? song.IndexedAtUtc,
            song.MusicBrainzId,
            song.MusicBrainzReleaseId);

        return ToTrack(row, playCount, likedAtUtc, lastPlayedAtUtc);
    }

    private static SubsonicTrack ToTrack(RawSongRow row, int playCount, DateTime? likedAtUtc, DateTime? lastPlayedAtUtc)
    {
        var title = !string.IsNullOrWhiteSpace(row.Title)
            ? row.Title.Trim()
            : Path.GetFileNameWithoutExtension(row.FileName);
        var artist = !string.IsNullOrWhiteSpace(row.Artist)
            ? row.Artist.Trim()
            : (!string.IsNullOrWhiteSpace(row.AlbumArtist) ? row.AlbumArtist.Trim() : AlbumProjection.UnknownArtist);
        var albumArtist = !string.IsNullOrWhiteSpace(row.AlbumArtist)
            ? row.AlbumArtist.Trim()
            : artist;
        var album = !string.IsNullOrWhiteSpace(row.Album)
            ? row.Album.Trim()
            : AlbumProjection.UnknownAlbum;

        var rawExt = !string.IsNullOrWhiteSpace(row.Extension)
            ? row.Extension.Trim()
            : Path.GetExtension(row.FileName);
        var normalizedExt = DownloadFilename.NormalizeExtension(rawExt);
        var suffix = normalizedExt.Length > 1 ? normalizedExt[1..].ToLowerInvariant() : "mp3";
        var contentType = DownloadFilename.MimeTypeForExtension(normalizedExt);

        var subsonicId = SubsonicIds.ForSong(row.Id);
        var artistId = SubsonicIds.ForArtist(albumArtist);
        var albumId = SubsonicIds.ForAlbum(albumArtist, album);
        var coverArtId = row.HasCoverArt ? subsonicId : null;
        var genres = LibraryAttributes.SplitGenres(row.Genre);
        var genre = genres.Count > 0 ? genres[0] : null;

        return new SubsonicTrack(
            Id: row.Id,
            SubsonicId: subsonicId,
            Title: title,
            Artist: artist,
            AlbumArtist: albumArtist,
            ArtistId: artistId,
            Album: album,
            AlbumId: albumId,
            TrackNumber: row.TrackNumber,
            DiscNumber: row.DiscNumber,
            Year: row.Year,
            Genre: genre,
            DurationSeconds: Math.Max(0, row.DurationSeconds ?? 0),
            FileSizeBytes: Math.Max(0, row.FileSizeBytes),
            Bitrate: row.Bitrate,
            Suffix: suffix,
            ContentType: contentType,
            HasCoverArt: row.HasCoverArt,
            CoverArtId: coverArtId,
            PlayCount: playCount,
            LikedAtUtc: likedAtUtc,
            LastPlayedAtUtc: lastPlayedAtUtc,
            CreatedAtUtc: row.CreatedAtUtc,
            MusicBrainzRecordingId: row.MusicBrainzRecordingId,
            MusicBrainzReleaseId: row.MusicBrainzReleaseId);
    }

    private static SubsonicLibrarySnapshot BuildSnapshot(List<SubsonicTrack> tracks)
    {
        var tracksById = new Dictionary<int, SubsonicTrack>(tracks.Count);
        var albumBuckets = new Dictionary<string, List<SubsonicTrack>>(StringComparer.Ordinal);

        foreach (var track in tracks)
        {
            tracksById[track.Id] = track;
            if (!albumBuckets.TryGetValue(track.AlbumId, out var list))
            {
                list = [];
                albumBuckets[track.AlbumId] = list;
            }
            list.Add(track);
        }

        var albums = new List<SubsonicAlbumView>(albumBuckets.Count);
        var albumsById = new Dictionary<string, SubsonicAlbumView>(albumBuckets.Count, StringComparer.Ordinal);
        var artistBuckets = new Dictionary<string, (string Name, List<SubsonicAlbumView> Albums)>(StringComparer.Ordinal);

        foreach (var (albumId, albumTracks) in albumBuckets)
        {
            albumTracks.Sort(static (a, b) =>
            {
                var disc = (a.DiscNumber ?? 1).CompareTo(b.DiscNumber ?? 1);
                if (disc != 0) return disc;
                var trk = (a.TrackNumber ?? int.MaxValue).CompareTo(b.TrackNumber ?? int.MaxValue);
                if (trk != 0) return trk;
                return StringComparer.InvariantCultureIgnoreCase.Compare(a.Title, b.Title);
            });

            var first = albumTracks[0];
            var coverTrack = albumTracks.FirstOrDefault(t => t.CoverArtId is not null);
            var year = albumTracks.Where(t => t.Year.HasValue).Select(t => t.Year).FirstOrDefault();
            var genre = albumTracks.Where(t => !string.IsNullOrWhiteSpace(t.Genre)).Select(t => t.Genre).FirstOrDefault();
            var duration = albumTracks.Sum(t => t.DurationSeconds);
            var playCount = albumTracks.Sum(t => t.PlayCount);
            var createdAt = albumTracks.Max(t => t.CreatedAtUtc);
            var lastPlayed = albumTracks.Where(t => t.LastPlayedAtUtc.HasValue).Select(t => t.LastPlayedAtUtc).Max();
            var starredAt = albumTracks.Where(t => t.LikedAtUtc.HasValue).Select(t => t.LikedAtUtc).Max();

            var album = new SubsonicAlbumView(
                Id: albumId,
                Name: first.Album,
                Artist: first.AlbumArtist,
                ArtistId: first.ArtistId,
                CoverArtId: coverTrack?.CoverArtId,
                Year: year,
                Genre: genre,
                SongCount: albumTracks.Count,
                DurationSeconds: duration,
                PlayCount: playCount,
                CreatedAtUtc: createdAt,
                LastPlayedAtUtc: lastPlayed,
                StarredAtUtc: starredAt,
                Songs: albumTracks);

            albums.Add(album);
            albumsById[albumId] = album;

            if (!artistBuckets.TryGetValue(album.ArtistId, out var artistEntry))
            {
                artistEntry = (album.Artist, []);
                artistBuckets[album.ArtistId] = artistEntry;
            }
            artistEntry.Albums.Add(album);
        }

        albums.Sort((a, b) =>
        {
            var cmp = StringComparer.InvariantCultureIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });

        var artists = new List<SubsonicArtistView>(artistBuckets.Count);
        var artistsById = new Dictionary<string, SubsonicArtistView>(artistBuckets.Count, StringComparer.Ordinal);

        foreach (var (artistId, (name, artistAlbums)) in artistBuckets)
        {
            artistAlbums.Sort((a, b) =>
            {
                var yearCmp = (a.Year ?? int.MaxValue).CompareTo(b.Year ?? int.MaxValue);
                if (yearCmp != 0) return yearCmp;
                return StringComparer.InvariantCultureIgnoreCase.Compare(a.Name, b.Name);
            });

            var coverArtId = artistAlbums.FirstOrDefault(a => a.CoverArtId is not null)?.CoverArtId;
            var artist = new SubsonicArtistView(
                Id: artistId,
                Name: name,
                CoverArtId: coverArtId,
                AlbumCount: artistAlbums.Count,
                Albums: artistAlbums);

            artists.Add(artist);
            artistsById[artistId] = artist;
        }

        artists.Sort((a, b) =>
        {
            var cmp = StringComparer.InvariantCultureIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });

        return new SubsonicLibrarySnapshot(tracks, tracksById, albums, albumsById, artists, artistsById);
    }

    private sealed record RawSongRow(
        int Id,
        string FileName,
        string? Title,
        string? Artist,
        string? AlbumArtist,
        string? Album,
        int? TrackNumber,
        int? DiscNumber,
        int? Year,
        string? Genre,
        int? DurationSeconds,
        long FileSizeBytes,
        int? Bitrate,
        string Extension,
        bool HasCoverArt,
        int PlayCount,
        DateTime? LikedAtUtc,
        DateTime? LastPlayedAtUtc,
        DateTime CreatedAtUtc,
        string? MusicBrainzRecordingId,
        string? MusicBrainzReleaseId);
}
