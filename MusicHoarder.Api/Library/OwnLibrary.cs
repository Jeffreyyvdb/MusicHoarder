using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// The columns of a caller's own song that <c>GET /songs</c>, <c>GET /api/albums</c> and
/// <c>GET /api/radio</c> are made from. Projected in SQL, so Postgres never reads the fingerprint
/// or the lyrics out of TOAST.
/// </summary>
internal sealed class OwnSongColumns
{
    public required int Id { get; init; }
    /// <summary>
    /// <see cref="RowVersions.List"/> as it was in the snapshot the other columns came from. Null
    /// where nothing keeps one (the tests' in-memory provider), and such a row is always read again.
    /// </summary>
    public required long? Version { get; init; }
    public required string SourcePath { get; init; }
    public required string FileName { get; init; }
    public required string Extension { get; init; }
    public required long FileSizeBytes { get; init; }
    public required DateTime IndexedAtUtc { get; init; }
    public required DateTime? AcquiredAtUtc { get; init; }
    public required DateTime? DeletedAtUtc { get; init; }
    public required string? Artist { get; init; }
    public required string? Artists { get; init; }
    /// <summary>Radio only.</summary>
    public required string? ArtistMusicBrainzIds { get; init; }
    public required string? AlbumArtist { get; init; }
    public required string? Album { get; init; }
    public required string? Title { get; init; }
    public required int? Year { get; init; }
    public required int? TrackNumber { get; init; }
    public required int? DurationSeconds { get; init; }
    public required int? DurationMs { get; init; }
    /// <summary><see cref="DurationSeconds"/> without the fallback to the tags. Radio only.</summary>
    public required int? MeasuredDurationSeconds { get; init; }
    public required int? Bitrate { get; init; }
    public required double? ReplayGainTrackGain { get; init; }
    public required double? ReplayGainTrackPeak { get; init; }
    public required double? ReplayGainAlbumGain { get; init; }
    public required double? ReplayGainAlbumPeak { get; init; }
    public required bool HasCoverArt { get; init; }
    public required DateTime LastModifiedUtc { get; init; }
    public required DateTime? CoverUpdatedAtUtc { get; init; }
    public required bool HasFingerprint { get; init; }
    public required string? Isrc { get; init; }
    public required string? MusicBrainzId { get; init; }
    public required string? MusicBrainzReleaseId { get; init; }
    public required string? SpotifyId { get; init; }
    public required string? AcoustIdTrackId { get; init; }
    public required string? LrclibId { get; init; }
    public required string? Genre { get; init; }
    public required string? ReleaseDate { get; init; }
    public required string? Label { get; init; }
    public required string? CatalogNumber { get; init; }
    public required string? Upc { get; init; }
    public required EnrichmentStatus EnrichmentStatus { get; init; }
    public required string? MatchedBy { get; init; }
    public required double? MatchConfidence { get; init; }
    public required string? MatchWarnings { get; init; }
    public required bool OriginalMetadataCaptured { get; init; }
    public required bool IsUnreleased { get; init; }
    public required bool IsDuplicate { get; init; }
    public required int? DuplicateOfId { get; init; }
    public required LibraryBuildStatus LibraryBuildStatus { get; init; }
    public required DateTime? LibraryBuiltAtUtc { get; init; }
    public required string? DestinationPath { get; init; }
    public required int? AudioAssetId { get; init; }
    public required LyricsStatus LyricsStatus { get; init; }
    public required bool HasSyncedLyrics { get; init; }
    public required bool HasPlainLyrics { get; init; }
    public required bool SyncedLyricsBlank { get; init; }
    public required bool PlainLyricsBlank { get; init; }
    public required bool? IsInstrumental { get; init; }
    public required bool HasTranscribedLyrics { get; init; }
    public required PreferredLyricsSource PreferredLyricsSource { get; init; }
    public required bool TranscriptionAlignedToReference { get; init; }
    public required LyricsSyncStatus LyricsSyncStatus { get; init; }
    public required int? LyricsSyncOffsetMs { get; init; }
    public required DateTime? LikedAtUtc { get; init; }
    public required int? Rating { get; init; }
    public required int PlayCount { get; init; }
    public required DateTime? LastPlayedAtUtc { get; init; }
    public required SongAcquisitionIntent AcquisitionIntent { get; init; }
    public required bool HasMusicVideo { get; init; }
    public required bool EveryProviderFoundNothing { get; init; }

    public bool IsBuilt =>
        LibraryBuildStatus == LibraryBuildStatus.Done && (DestinationPath != null || AudioAssetId != null);

    public SongSortKey SortKey => new(Artist, Album, TrackNumber, Title, FileName, Id);

    internal static IQueryable<OwnSongColumns> Project(IQueryable<SongMetadata> songs) => songs.Select(s => new OwnSongColumns
    {
        Id = s.Id,
        Version = EF.Property<long?>(s, RowVersions.List),
        SourcePath = s.SourcePath,
        FileName = s.FileName,
        Extension = s.Extension,
        FileSizeBytes = s.FileSizeBytes,
        IndexedAtUtc = s.IndexedAtUtc,
        AcquiredAtUtc = s.AcquiredAtUtc,
        DeletedAtUtc = s.DeletedAtUtc,
        Artist = s.Artist,
        Artists = s.Artists,
        ArtistMusicBrainzIds = s.ArtistMusicBrainzIds,
        AlbumArtist = s.AlbumArtist,
        Album = s.Album,
        Title = s.Title,
        Year = s.Year,
        TrackNumber = s.TrackNumber,
        // fpcalc writes DurationSeconds; a row it never measured may still know its length
        // from its tags (DurationMs), and a list showing "—" for it reads as broken.
        DurationSeconds = s.DurationSeconds ?? s.DurationMs / 1000,
        DurationMs = s.DurationMs,
        MeasuredDurationSeconds = s.DurationSeconds,
        Bitrate = s.Bitrate,
        ReplayGainTrackGain = s.ReplayGainTrackGain,
        ReplayGainTrackPeak = s.ReplayGainTrackPeak,
        ReplayGainAlbumGain = s.ReplayGainAlbumGain,
        ReplayGainAlbumPeak = s.ReplayGainAlbumPeak,
        HasCoverArt = s.HasCoverArt,
        // The row's last-modified stamp and cover-write stamp, so the list can compute the cover
        // version token (the `?v=` on cover URLs that may be cached immutably).
        LastModifiedUtc = s.LastModifiedUtc,
        CoverUpdatedAtUtc = s.CoverUpdatedAtUtc,
        // Stored boolean flags: avoids detoasting multi-KB Chromaprint fingerprints and
        // lyrics blobs across the whole library in PostgreSQL.
        HasFingerprint = s.HasFingerprint,
        Isrc = s.Isrc,
        MusicBrainzId = s.MusicBrainzId,
        MusicBrainzReleaseId = s.MusicBrainzReleaseId,
        SpotifyId = s.SpotifyId,
        AcoustIdTrackId = s.AcoustIdTrackId,
        LrclibId = s.LrclibId,
        Genre = s.Genre,
        ReleaseDate = s.ReleaseDate,
        Label = s.Label,
        CatalogNumber = s.CatalogNumber,
        Upc = s.Upc,
        EnrichmentStatus = s.EnrichmentStatus,
        MatchedBy = s.MatchedBy,
        MatchConfidence = s.MatchConfidence,
        MatchWarnings = s.MatchWarnings,
        OriginalMetadataCaptured = s.OriginalMetadataCaptured,
        IsUnreleased = s.IsUnreleased,
        IsDuplicate = s.IsDuplicate,
        DuplicateOfId = s.DuplicateOfId,
        LibraryBuildStatus = s.LibraryBuildStatus,
        LibraryBuiltAtUtc = s.LibraryBuiltAtUtc,
        DestinationPath = s.DestinationPath,
        AudioAssetId = s.AudioAssetId,
        LyricsStatus = s.LyricsStatus,
        HasSyncedLyrics = s.HasSyncedLyrics,
        HasPlainLyrics = s.HasPlainLyrics,
        SyncedLyricsBlank = !s.HasNonBlankSyncedLyrics,
        PlainLyricsBlank = !s.HasNonBlankPlainLyrics,
        IsInstrumental = s.IsInstrumental,
        HasTranscribedLyrics = s.HasTranscribedLyrics,
        PreferredLyricsSource = s.PreferredLyricsSource,
        TranscriptionAlignedToReference = s.TranscriptionAlignedToReference,
        LyricsSyncStatus = s.LyricsSyncStatus,
        LyricsSyncOffsetMs = s.LyricsSyncOffsetMs,
        LikedAtUtc = s.LikedAtUtc,
        Rating = s.Rating,
        PlayCount = s.PlayCount,
        LastPlayedAtUtc = s.LastPlayedAtUtc,
        AcquisitionIntent = s.AcquisitionIntent,
        // "There is a music video on disk for this track." Same predicate the stream endpoint
        // gates on and the share tracklist already uses, reached through the one-to-one nav so
        // EF emits a LEFT JOIN on the unique IX_SongMusicVideos_SongId — no extra round-trip.
        // Deliberately NOT VideoInfoDto.FileMissing: that needs a per-row File.Exists, which is
        // not something to do thousands of times in a full-library listing — and a file's
        // presence is not a row version, so the list could no longer be answered with a 304.
        // Stamp: the SongMusicVideos rows of the caller's songs.
        HasMusicVideo = s.MusicVideo != null
            && s.MusicVideo.Status == MusicVideoStatus.Ready
            && s.MusicVideo.FilePath != null
            && s.MusicVideo.PurgedAtUtc == null,
        EveryProviderFoundNothing = s.EveryProviderFoundNothing,
    });
}

/// <summary>One of the caller's own songs, with the list row last made from it.</summary>
internal sealed class OwnSong(OwnSongColumns columns)
{
    private OwnSongListRow? _listed;

    public OwnSongColumns Columns { get; } = columns;

    /// <summary>
    /// The song's row in <c>GET /songs</c>. The same object as last time when what the row takes from
    /// outside the song is the same too, which is what keeps its rendered JSON.
    /// </summary>
    public OwnSongListRow ListedAs(OwnSongContext context)
    {
        var listed = _listed;
        if (listed is null || listed.Context != context)
            _listed = listed = OwnSongListRow.From(Columns, context);
        return listed;
    }
}

/// <summary>
/// A caller's own songs, in the order both lists show them, and the Spotify dates both derive from.
/// Never changed once made: a refresh makes a new one that shares the songs that did not change.
/// </summary>
internal sealed record OwnLibrary(IReadOnlyList<OwnSong> Songs, SpotifySaveDates SaveDates)
{
    /// <param name="songs">The caller's own rows, through the ambient tenancy filter.</param>
    /// <param name="previous">
    /// What an earlier read of the <b>same</b> query gave the same caller. Its songs are reused where
    /// the row has not been written since.
    /// </param>
    public static async Task<OwnLibrary> ReadAsync(
        MusicHoarderDbContext db, IQueryable<SongMetadata> songs, OwnLibrary? previous, CancellationToken ct)
    {
        // Provenance and Spotify save dates, loaded once and shared by both lists so the track list
        // and the album grid can never disagree about when a track arrived.
        var saveDates = await SpotifySaveDates.LoadAsync(db, ct);
        return new OwnLibrary(
            previous is { Songs.Count: > 0 }
                ? await RefreshAsync(songs, previous.Songs, ct)
                : await ReadSortedAsync(songs, ct),
            saveDates);
    }

    private static async Task<List<OwnSong>> ReadSortedAsync(IQueryable<SongMetadata> songs, CancellationToken ct)
    {
        var columns = await OwnSongColumns.Project(songs).ToListAsync(ct);
        // Sort in memory rather than in PostgreSQL: an unindexed 5-column COALESCE ORDER BY over
        // 10k+ wide tuples spends ~150ms sorting in Postgres. InvariantCulture matches the
        // locale-aware alphabetical ordering used by AlbumProjection.Names, and Id provides a
        // deterministic final tie-breaker since List.Sort is unstable and SQL returns unordered rows.
        SongListOrdering.SortInPlace(columns, c => c.SortKey);
        return columns.ConvertAll(c => new OwnSong(c));
    }

    /// <summary>
    /// Reads every row's version, then in full only the rows whose version is not the one held. A
    /// write between the two reads is safe: the version kept is the one read with the columns, never
    /// the one that found the row changed.
    /// </summary>
    private static async Task<IReadOnlyList<OwnSong>> RefreshAsync(
        IQueryable<SongMetadata> songs, IReadOnlyList<OwnSong> held, CancellationToken ct)
    {
        var current = await songs
            .Select(s => new
            {
                s.Id,
                Version = EF.Property<long?>(s, RowVersions.List),
                // Another table's row, so the song's own version does not speak for it.
                HasMusicVideo = s.MusicVideo != null
                    && s.MusicVideo.Status == MusicVideoStatus.Ready
                    && s.MusicVideo.FilePath != null
                    && s.MusicVideo.PurgedAtUtc == null,
            })
            .ToDictionaryAsync(s => s.Id, ct);

        var kept = new List<OwnSong>(current.Count);
        foreach (var song in held)
        {
            if (current.TryGetValue(song.Columns.Id, out var now)
                && now.Version is { } version
                && version == song.Columns.Version
                && now.HasMusicVideo == song.Columns.HasMusicVideo)
            {
                kept.Add(song);
                current.Remove(song.Columns.Id);
            }
        }

        if (current.Count == 0)
            return kept;
        // Past this many, one plain read is cheaper than a long list of ids.
        if (current.Count > kept.Count)
            return await ReadSortedAsync(songs, ct);

        var changedIds = current.Keys.ToList();
        return Merge(kept, await ReadSortedAsync(songs.Where(s => changedIds.Contains(s.Id)), ct));
    }

    /// <summary>Two lists in list order into one.</summary>
    private static List<OwnSong> Merge(List<OwnSong> kept, List<OwnSong> changed)
    {
        var merged = new List<OwnSong>(kept.Count + changed.Count);
        var next = 0;
        foreach (var song in changed)
        {
            var key = song.Columns.SortKey;
            // Binary search, so a long run of unchanged songs costs a dozen string comparisons.
            int low = next, high = kept.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (SongListOrdering.Compare(kept[middle].Columns.SortKey, key) < 0)
                    low = middle + 1;
                else
                    high = middle;
            }
            merged.AddRange(kept.GetRange(next, low - next));
            merged.Add(song);
            next = low;
        }
        merged.AddRange(kept.GetRange(next, kept.Count - next));
        return merged;
    }
}
