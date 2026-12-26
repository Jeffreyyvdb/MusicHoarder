using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Sharing;

/// <summary>
/// Builds the grantee-facing song rows for a resolved <see cref="ILibraryScope"/>.
///
/// <para>
/// Used by <c>GET /songs</c> (<see cref="BuildAsync"/>), <c>GET /api/albums</c>
/// (<see cref="BuildAlbumRowsAsync"/>), and <c>GET /api/radio</c>
/// (<see cref="BuildRadioRowsAsync"/>) for granted slices, so all three enforce the same
/// <see cref="SharedSongRowDto"/> privacy surface while projecting only the columns each
/// endpoint reads.
/// </para>
/// </summary>
public static class SharedSongProjection
{
    public static async Task<(List<SharedSongRowDto> Songs, List<GrantorDto> Grantors)> BuildAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        Guid callerId,
        CancellationToken ct)
    {
        if (scope.GrantedSlices.Count == 0)
            return ([], []);

        // Three reads, each covered by LibraryChangeStamp so the library lists can answer 304: every
        // Songs row of each grantor (it does not narrow to the granted subset), those songs'
        // SongMusicVideos rows, and the caller's UserSongStates. A fourth read has to be added there.
        //
        // Projected in SQL rather than materializing full SongMetadata entities so PostgreSQL never
        // detoasts unbounded text columns (fingerprints, official/romanized/translated lyrics, tag
        // snapshots) and never runs an unindexed 7-column COALESCE sort. Grantors are disjoint by
        // construction (ScopeSongs pins every branch to one OwnerUserId), so per-slice queries
        // cannot produce cross-slice duplicates.
        var bySlice = new List<(LibrarySlice Slice, List<ProjectedSharedSong> Rows)>();
        foreach (var slice in scope.GrantedSlices)
        {
            var rows = await Project(scope.SongsFor(db, slice)).ToListAsync(ct);
            SortInPlace(rows);
            bySlice.Add((slice, rows));
        }

        var songIds = bySlice.SelectMany(x => x.Rows).Select(s => s.Id).ToList();
        if (songIds.Count == 0)
        {
            return ([], scope.GrantedSlices
                .Select(s => new GrantorDto(s.GrantorUserId, s.GrantorDisplayName, 0))
                .ToList());
        }

        // Filter bypassed deliberately: SongMusicVideo is scoped by its parent song's owner, so an
        // ambient-filtered read returns nothing for a grantee and every shared track would report
        // "no video". Safe here because songIds is already the authorized set.
        var videoSongIds = await db.SongMusicVideos.IgnoreQueryFilters().AsNoTracking()
            .Where(v => songIds.Contains(v.SongId)
                && v.Status == MusicVideoStatus.Ready && v.FilePath != null && v.PurgedAtUtc == null)
            .Select(v => v.SongId)
            .ToHashSetAsync(ct);

        var stateBySongId = await LoadUserStatesAsync(db, callerId, songIds, ct);

        var songs = new List<SharedSongRowDto>(songIds.Count);
        var grantors = new List<GrantorDto>(bySlice.Count);

        foreach (var (slice, rows) in bySlice)
        {
            foreach (var row in rows)
            {
                songs.Add(ToDto(
                    row,
                    slice.GrantorUserId,
                    videoSongIds.Contains(row.Id),
                    stateBySongId.GetValueOrDefault(row.Id)));
            }

            grantors.Add(new GrantorDto(slice.GrantorUserId, slice.GrantorDisplayName, rows.Count));
        }

        return (songs, grantors);
    }

    /// <summary>
    /// Lean shared projection for <c>GET /api/radio</c>: projects only the 10 song fields read by
    /// <see cref="RadioTrackRow"/>, skips <c>SongMusicVideos</c> and lyrics presence checks, and
    /// skips sorting because <see cref="RadioRanker.Rank"/> ignores input order.
    /// </summary>
    public static async Task<List<RadioTrackRow>> BuildRadioRowsAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        Guid callerId,
        CancellationToken ct)
    {
        if (scope.GrantedSlices.Count == 0)
            return [];

        var projected = new List<ProjectedRadioSong>();
        foreach (var slice in scope.GrantedSlices)
        {
            var rows = await ProjectRadio(scope.SongsFor(db, slice)).ToListAsync(ct);
            projected.AddRange(rows);
        }

        if (projected.Count == 0)
            return [];

        var songIds = projected.Select(s => s.Id).ToList();
        var stateBySongId = await LoadUserStatesAsync(db, callerId, songIds, ct);

        var result = new List<RadioTrackRow>(projected.Count);
        foreach (var row in projected)
        {
            var state = stateBySongId.GetValueOrDefault(row.Id);
            result.Add(new RadioTrackRow(
                row.Id,
                row.Artist,
                row.AlbumArtist,
                row.Artists,
                ArtistMusicBrainzIds: null,
                row.Album,
                row.Genre,
                row.Label,
                row.Year,
                row.DurationSeconds,
                state?.PlayCount ?? 0,
                state?.LikedAtUtc,
                state?.LastPlayedAtUtc,
                row.IsBuilt));
        }

        return result;
    }

    /// <summary>
    /// Lean shared projection for <c>GET /api/albums</c>: pushes <paramref name="builtOnly"/> into
    /// SQL, projects only the 18 song fields required by <see cref="AlbumTrackRow"/> plus
    /// <c>DiscNumber</c> for per-slice <see cref="SongListOrdering.SortInPlace{T}"/>, skips
    /// <c>SongMusicVideos</c> and lyrics presence checks, and preserves every withheld field from
    /// <see cref="SharedSongRowDto"/>.
    /// </summary>
    internal static async Task<List<AlbumTrackRow>> BuildAlbumRowsAsync(
        MusicHoarderDbContext db,
        ILibraryScope scope,
        Guid callerId,
        bool builtOnly,
        CancellationToken ct)
    {
        if (scope.GrantedSlices.Count == 0)
            return [];

        var projected = new List<ProjectedAlbumSong>();
        foreach (var slice in scope.GrantedSlices)
        {
            var rows = await ProjectAlbum(scope.SongsFor(db, slice), builtOnly).ToListAsync(ct);
            SortAlbumInPlace(rows);
            projected.AddRange(rows);
        }

        if (projected.Count == 0)
            return [];

        var songIds = projected.Select(s => s.Id).ToList();
        var stateBySongId = await LoadUserStatesAsync(db, callerId, songIds, ct);

        var result = new List<AlbumTrackRow>(projected.Count);
        foreach (var row in projected)
        {
            var state = stateBySongId.GetValueOrDefault(row.Id);
            result.Add(new AlbumTrackRow(
                row.Id,
                row.FileName,
                DestinationPath: null,
                row.Album,
                row.AlbumArtist,
                row.Artist,
                row.Artists,
                row.Title,
                row.TrackNumber,
                row.Year,
                row.DurationSeconds,
                row.FileSizeBytes,
                row.Genre,
                row.Label,
                CatalogNumber: null,
                Upc: null,
                row.ReleaseDate,
                row.MusicBrainzReleaseId,
                row.HasCoverArt,
                state?.PlayCount ?? 0,
                state?.LikedAtUtc,
                IsAlbumFill: false,
                row.IsBuilt,
                IsUnreleased: false,
                SpotifyAddedAtUtc: null,
                // The shared row's acquisition date already falls back to its index time, so the
                // index stamp AddedAt would fall back to is never read; it is given the same value.
                row.AcquiredAtUtc,
                LibraryBuiltAtUtc: null,
                IndexedAtUtc: row.AcquiredAtUtc,
                Extension: row.Extension,
                Bitrate: row.Bitrate));
        }

        return result;
    }

    private static Task<Dictionary<int, UserSongState>> LoadUserStatesAsync(
        MusicHoarderDbContext db,
        Guid callerId,
        List<int> songIds,
        CancellationToken ct) =>
        // The caller's OWN listening state. The explicit UserId predicate sits on top of the
        // ambient filter rather than relying on it, so this stays correct if the filter changes.
        db.UserSongStates.AsNoTracking()
            .Where(f => f.UserId == callerId && songIds.Contains(f.SongId))
            .ToDictionaryAsync(f => f.SongId, ct);

    internal static IQueryable<ProjectedRadioSong> ProjectRadio(IQueryable<SongMetadata> query) =>
        query.Select(s => new ProjectedRadioSong
        {
            Id = s.Id,
            Artist = s.Artist,
            AlbumArtist = s.AlbumArtist,
            Artists = s.Artists,
            Album = s.Album,
            Genre = s.Genre,
            Label = s.Label,
            Year = s.Year,
            DurationSeconds = s.DurationSeconds ?? s.DurationMs / 1000,
            IsBuilt = s.LibraryBuildStatus == LibraryBuildStatus.Done
                && (!string.IsNullOrWhiteSpace(s.DestinationPath) || s.AudioAssetId != null),
        });

    internal static IQueryable<ProjectedAlbumSong> ProjectAlbum(IQueryable<SongMetadata> query, bool builtOnly)
    {
        if (builtOnly)
        {
            query = query.Where(s => s.LibraryBuildStatus == LibraryBuildStatus.Done
                && (!string.IsNullOrWhiteSpace(s.DestinationPath) || s.AudioAssetId != null));
        }

        return query.Select(s => new ProjectedAlbumSong
        {
            Id = s.Id,
            FileName = s.FileName,
            Extension = s.Extension,
            Bitrate = s.Bitrate,
            Album = s.Album,
            AlbumArtist = s.AlbumArtist,
            Artist = s.Artist,
            Artists = s.Artists,
            Title = s.Title,
            TrackNumber = s.TrackNumber,
            DiscNumber = s.DiscNumber,
            Year = s.Year,
            DurationSeconds = s.DurationSeconds ?? s.DurationMs / 1000,
            FileSizeBytes = s.FileSizeBytes,
            Genre = s.Genre,
            Label = s.Label,
            ReleaseDate = s.ReleaseDate,
            MusicBrainzReleaseId = s.MusicBrainzReleaseId,
            HasCoverArt = s.HasCoverArt,
            AcquiredAtUtc = s.AcquiredAtUtc ?? s.IndexedAtUtc,
            IsBuilt = s.LibraryBuildStatus == LibraryBuildStatus.Done
                && (!string.IsNullOrWhiteSpace(s.DestinationPath) || s.AudioAssetId != null),
        });
    }

    internal static void SortAlbumInPlace(List<ProjectedAlbumSong> rows)
    {
        // Match BuildAsync's 7-key order (including DiscNumber ?? 1) so AlbumProjection.Build sees
        // the exact same first-row arrival order for title, artist, cover, and catalog fields.
        SongListOrdering.SortInPlace(
            rows,
            s => new SongSortKey(s.Artist, s.Album, s.TrackNumber, s.Title, s.FileName, s.Id, s.DiscNumber),
            includeDisc: true);
    }

    internal static IQueryable<ProjectedSharedSong> Project(IQueryable<SongMetadata> query) =>
        SharedLyricsProjection.ProjectWithLyrics(query, (s, lyrics) => new ProjectedSharedSong
        {
            Id = s.Id,
            FileName = s.FileName,
            Extension = s.Extension,
            FileSizeBytes = s.FileSizeBytes,
            Artist = s.Artist,
            Artists = s.Artists,
            AlbumArtist = s.AlbumArtist,
            Album = s.Album,
            Title = s.Title,
            Year = s.Year,
            TrackNumber = s.TrackNumber,
            DiscNumber = s.DiscNumber,
            DurationSeconds = s.DurationSeconds ?? s.DurationMs / 1000,
            DurationMs = s.DurationMs,
            Bitrate = s.Bitrate,
            ReplayGainTrackGain = s.ReplayGainTrackGain,
            ReplayGainTrackPeak = s.ReplayGainTrackPeak,
            ReplayGainAlbumGain = s.ReplayGainAlbumGain,
            ReplayGainAlbumPeak = s.ReplayGainAlbumPeak,
            Genre = s.Genre,
            ReleaseDate = s.ReleaseDate,
            OriginalReleaseDate = s.OriginalReleaseDate,
            Label = s.Label,
            MusicBrainzId = s.MusicBrainzId,
            MusicBrainzReleaseId = s.MusicBrainzReleaseId,
            Isrc = s.Isrc,
            SpotifyId = s.SpotifyId,
            HasCoverArt = s.HasCoverArt,
            AcquiredAtUtc = s.AcquiredAtUtc ?? s.IndexedAtUtc,
            IsBuilt = s.LibraryBuildStatus == LibraryBuildStatus.Done
                && (!string.IsNullOrWhiteSpace(s.DestinationPath) || s.AudioAssetId != null),
            Lyrics = lyrics,
        });

    internal static void SortInPlace(List<ProjectedSharedSong> rows)
    {
        // Sort in memory rather than in PostgreSQL: matches GET /songs and GET /api/albums
        // (InvariantCulture + deterministic Id tie-break, plus DiscNumber ?? 1). Rows that tie on
        // all metadata keys still get a deterministic order so LibraryChangeStamp stays stable.
        SongListOrdering.SortInPlace(
            rows,
            s => new SongSortKey(s.Artist, s.Album, s.TrackNumber, s.Title, s.FileName, s.Id, s.DiscNumber),
            includeDisc: true);
    }

    private static SharedSongRowDto ToDto(
        ProjectedSharedSong row,
        Guid sharedByUserId,
        bool hasMusicVideo,
        UserSongState? state)
    {
        var lyrics = row.Lyrics.ResolveDisplayFlags();

        return new SharedSongRowDto
        {
            Id = row.Id,
            FileName = row.FileName,
            Extension = row.Extension,
            FileSizeBytes = row.FileSizeBytes,
            Artist = row.Artist,
            Artists = row.Artists,
            AlbumArtist = row.AlbumArtist,
            Album = row.Album,
            Title = row.Title,
            Year = row.Year,
            TrackNumber = row.TrackNumber,
            DiscNumber = row.DiscNumber,
            DurationSeconds = row.DurationSeconds,
            DurationMs = row.DurationMs,
            Bitrate = row.Bitrate,
            ReplayGainTrackGain = row.ReplayGainTrackGain,
            ReplayGainTrackPeak = row.ReplayGainTrackPeak,
            ReplayGainAlbumGain = row.ReplayGainAlbumGain,
            ReplayGainAlbumPeak = row.ReplayGainAlbumPeak,
            Genre = row.Genre,
            ReleaseDate = row.ReleaseDate,
            OriginalReleaseDate = row.OriginalReleaseDate,
            Label = row.Label,
            MusicBrainzId = row.MusicBrainzId,
            MusicBrainzReleaseId = row.MusicBrainzReleaseId,
            Isrc = row.Isrc,
            SpotifyId = row.SpotifyId,
            HasCoverArt = row.HasCoverArt,
            HasSyncedLyrics = lyrics.HasSyncedLyrics,
            HasPlainLyrics = lyrics.HasPlainLyrics,
            IsInstrumental = lyrics.IsInstrumental,
            HasMusicVideo = hasMusicVideo,
            AcquiredAtUtc = row.AcquiredAtUtc,
            IsBuilt = row.IsBuilt,
            SharedByUserId = sharedByUserId,
            LikedAtUtc = state?.LikedAtUtc,
            PlayCount = state?.PlayCount ?? 0,
            LastPlayedAtUtc = state?.LastPlayedAtUtc,
        };
    }

    internal sealed record ProjectedSharedSong
    {
        public required int Id { get; init; }
        public required string FileName { get; init; }
        public required string Extension { get; init; }
        public required long FileSizeBytes { get; init; }
        public string? Artist { get; init; }
        public string? Artists { get; init; }
        public string? AlbumArtist { get; init; }
        public string? Album { get; init; }
        public string? Title { get; init; }
        public int? Year { get; init; }
        public int? TrackNumber { get; init; }
        public int? DiscNumber { get; init; }
        public int? DurationSeconds { get; init; }
        public int? DurationMs { get; init; }
        public int? Bitrate { get; init; }
        public double? ReplayGainTrackGain { get; init; }
        public double? ReplayGainTrackPeak { get; init; }
        public double? ReplayGainAlbumGain { get; init; }
        public double? ReplayGainAlbumPeak { get; init; }
        public string? Genre { get; init; }
        public string? ReleaseDate { get; init; }
        public string? OriginalReleaseDate { get; init; }
        public string? Label { get; init; }
        public string? MusicBrainzId { get; init; }
        public string? MusicBrainzReleaseId { get; init; }
        public string? Isrc { get; init; }
        public string? SpotifyId { get; init; }
        public bool HasCoverArt { get; init; }
        public DateTime AcquiredAtUtc { get; init; }
        public bool IsBuilt { get; init; }
        public required ProjectedLyricsPresence Lyrics { get; init; }
    }

    internal sealed record ProjectedRadioSong
    {
        public required int Id { get; init; }
        public string? Artist { get; init; }
        public string? AlbumArtist { get; init; }
        public string? Artists { get; init; }
        public string? Album { get; init; }
        public string? Genre { get; init; }
        public string? Label { get; init; }
        public int? Year { get; init; }
        public int? DurationSeconds { get; init; }
        public bool IsBuilt { get; init; }
    }

    internal sealed record ProjectedAlbumSong
    {
        public required int Id { get; init; }
        public required string FileName { get; init; }
        public required string Extension { get; init; }
        public int? Bitrate { get; init; }
        public string? Album { get; init; }
        public string? AlbumArtist { get; init; }
        public string? Artist { get; init; }
        public string? Artists { get; init; }
        public string? Title { get; init; }
        public int? TrackNumber { get; init; }
        public int? DiscNumber { get; init; }
        public int? Year { get; init; }
        public int? DurationSeconds { get; init; }
        public required long FileSizeBytes { get; init; }
        public string? Genre { get; init; }
        public string? Label { get; init; }
        public string? ReleaseDate { get; init; }
        public string? MusicBrainzReleaseId { get; init; }
        public bool HasCoverArt { get; init; }
        public DateTime AcquiredAtUtc { get; init; }
        public bool IsBuilt { get; init; }
    }
}
