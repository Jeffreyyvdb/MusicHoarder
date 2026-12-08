using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Contracts;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Sharing;

/// <summary>
/// Builds the grantee-facing song rows for a resolved <see cref="ILibraryScope"/>.
///
/// <para>
/// Used by <c>GET /songs</c>, <c>GET /api/albums</c> and <c>GET /api/radio</c> for a granted slice,
/// so all three publish exactly the same fields of another account's songs.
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
            .Where(v => songIds.Contains(v.SongId))
            .Select(v => v.SongId)
            .ToHashSetAsync(ct);

        // The caller's OWN listening state. The explicit UserId predicate sits on top of the
        // ambient filter rather than relying on it, so this stays correct if the filter changes.
        var stateBySongId = await db.UserSongStates.AsNoTracking()
            .Where(f => f.UserId == callerId && songIds.Contains(f.SongId))
            .ToDictionaryAsync(f => f.SongId, ct);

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

    internal static IQueryable<ProjectedSharedSong> Project(IQueryable<SongMetadata> query) =>
        query.Select(s => new ProjectedSharedSong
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
            LyricsStatus = s.LyricsStatus,
            IsInstrumental = s.IsInstrumental,
            PreferredLyricsSource = s.PreferredLyricsSource,
            HasNonBlankSyncedLyrics = s.HasNonBlankSyncedLyrics,
            HasNonBlankPlainLyrics = s.HasNonBlankPlainLyrics,
            // Guarded with HasTranscribedLyrics so PostgreSQL short-circuits and never detoasts
            // Transcribed* text columns for rows without a stored transcription.
            // Keep the ternary form so EF Core translates it to SQL CASE WHEN rather than AND.
#pragma warning disable IDE0075
            HasNonBlankTranscribedSyncedLyrics = s.HasTranscribedLyrics
                ? !string.IsNullOrWhiteSpace(s.TranscribedSyncedLyrics)
                : false,
            HasNonBlankTranscribedPlainLyrics = s.HasTranscribedLyrics
                ? !string.IsNullOrWhiteSpace(s.TranscribedPlainLyrics)
                : false,
#pragma warning restore IDE0075
        });

    internal static void SortInPlace(List<ProjectedSharedSong> rows)
    {
        // Sort in memory rather than in PostgreSQL: matches GET /songs and GET /api/albums
        // (InvariantCulture + deterministic Id tie-break, plus DiscNumber ?? 1). Rows that tie on
        // all metadata keys still get a deterministic order so LibraryChangeStamp stays stable.
        var names = StringComparer.InvariantCulture;
        rows.Sort((a, b) =>
        {
            var cmp = names.Compare(a.Artist ?? string.Empty, b.Artist ?? string.Empty);
            if (cmp != 0) return cmp;
            cmp = names.Compare(a.Album ?? string.Empty, b.Album ?? string.Empty);
            if (cmp != 0) return cmp;
            cmp = (a.DiscNumber ?? 1).CompareTo(b.DiscNumber ?? 1);
            if (cmp != 0) return cmp;
            cmp = (a.TrackNumber ?? 0).CompareTo(b.TrackNumber ?? 0);
            if (cmp != 0) return cmp;
            cmp = names.Compare(a.Title ?? string.Empty, b.Title ?? string.Empty);
            if (cmp != 0) return cmp;
            cmp = names.Compare(a.FileName, b.FileName);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });
    }

    private static SharedSongRowDto ToDto(
        ProjectedSharedSong row,
        Guid sharedByUserId,
        bool hasMusicVideo,
        UserSongState? state)
    {
        var hasOfficialWords = row.HasNonBlankSyncedLyrics || row.HasNonBlankPlainLyrics;
        var hasTranscribedWords = row.HasNonBlankTranscribedSyncedLyrics || row.HasNonBlankTranscribedPlainLyrics;
        var useTranscribed = SongMetadata.ComputeUseTranscribedForDisplay(
            row.LyricsStatus,
            hasTranscribedWords,
            row.PreferredLyricsSource,
            hasOfficialWords);

        var hasSyncedLyrics = useTranscribed ? row.HasNonBlankTranscribedSyncedLyrics : row.HasNonBlankSyncedLyrics;
        var hasPlainLyrics = useTranscribed ? row.HasNonBlankTranscribedPlainLyrics : row.HasNonBlankPlainLyrics;
        var isInstrumental = SongMetadata.ComputeShowsAsInstrumental(
            row.LyricsStatus,
            row.IsInstrumental,
            hasDisplayWords: hasSyncedLyrics || hasPlainLyrics);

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
            Genre = row.Genre,
            ReleaseDate = row.ReleaseDate,
            OriginalReleaseDate = row.OriginalReleaseDate,
            Label = row.Label,
            MusicBrainzId = row.MusicBrainzId,
            MusicBrainzReleaseId = row.MusicBrainzReleaseId,
            Isrc = row.Isrc,
            SpotifyId = row.SpotifyId,
            HasCoverArt = row.HasCoverArt,
            HasSyncedLyrics = hasSyncedLyrics,
            HasPlainLyrics = hasPlainLyrics,
            IsInstrumental = isInstrumental,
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
        public LyricsStatus LyricsStatus { get; init; }
        public bool? IsInstrumental { get; init; }
        public PreferredLyricsSource PreferredLyricsSource { get; init; }
        public bool HasNonBlankSyncedLyrics { get; init; }
        public bool HasNonBlankPlainLyrics { get; init; }
        public bool HasNonBlankTranscribedSyncedLyrics { get; init; }
        public bool HasNonBlankTranscribedPlainLyrics { get; init; }
    }
}
