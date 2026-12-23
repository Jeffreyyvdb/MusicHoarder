using System.ComponentModel.DataAnnotations;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;

namespace MusicHoarder.Api.Persistence;

public record EnrichmentMatchData(
    string? Artist,
    string? AlbumArtist,
    string? Title,
    int? Year,
    int? TrackNumber,
    string? MusicBrainzId,
    string? MusicBrainzReleaseId,
    string? SpotifyId,
    string? AcoustIdTrackId,
    string? Isrc,
    string MatchedBy,
    double AdjustedScore,
    string? WarningsJson,
    EnrichmentStatus RecommendedStatus,
    string? Album = null,
    string? Artists = null,
    string? ArtistMusicBrainzIds = null,
    string? AlbumArtistMusicBrainzId = null,
    string? MusicBrainzReleaseGroupId = null,
    int? DiscNumber = null,
    int? TotalDiscs = null,
    int? TotalTracks = null,
    bool? IsCompilation = null,
    string? ReleaseTypePrimary = null,
    string? ReleaseTypes = null,
    string? Genre = null,
    string? ReleaseDate = null,
    string? OriginalReleaseDate = null,
    string? Label = null,
    string? CatalogNumber = null,
    string? Upc = null,
    string? Composer = null,
    string? Copyright = null,
    string? ArtistSort = null,
    string? AlbumArtistSort = null);

/// <summary>
/// Why this track is in the collection — did the owner ask for it, or did the app add it on their
/// behalf? <see cref="Explicit"/> is deliberately <c>0</c>: it is the column default, so every row
/// that predates album completion (and every scanned, synced or user-requested row after it) is
/// "mine" with no backfill. Absence of information means the owner wanted it.
/// </summary>
public enum SongAcquisitionIntent
{
    /// <summary>The owner asked for this track — a scanned source file, a Spotify like, a playlist, a URL import.</summary>
    Explicit = 0,

    /// <summary>
    /// Added only because the owner already had another track from the same album (see
    /// <c>AlbumCompletionSweep</c>). Shown in All tracks and the album view, excluded from "My music"
    /// until the owner likes it.
    /// </summary>
    AlbumFill = 1,
}

public class SongMetadata
{
    private const int MaxErrorLength = 1024;
    private const int MaxLyricsCharacters = 131_072;

    [Key]
    public int Id { get; set; }

    /// <summary>
    /// Owner of this row. Scoped by the EF global query filter so users only ever see their own.
    /// Background services bypass the filter via <c>IgnoreQueryFilters()</c> and explicitly pass
    /// the owner id from <see cref="MusicHoarder.Api.Auth.IOwnerLookupService"/>.
    /// </summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>
    /// True for rows inserted by the demo seeder. Scanner reconciliation and LibraryBuilder skip
    /// these so we don't try to read a file off disk that doesn't exist.
    /// </summary>
    public bool IsSynthetic { get; set; }

    public required string SourcePath { get; set; }
    public required long FileSizeBytes { get; set; }

    private string _fileName = string.Empty;
    public required string FileName
    {
        get => _fileName;
        set
        {
            _fileName = value;
            NormalizedFileName = ComputeNormalizedFileName(value);
        }
    }

    public required string Extension { get; set; }
    public required DateTime LastModifiedUtc { get; set; }

    /// <summary>
    /// The stored file this row plays: an <see cref="Persistence.AudioAsset"/> with the same bytes as
    /// <see cref="SourcePath"/>. Set by a hosted build, a hosted download and the adoption job; cleared
    /// whenever the row's file changes. A song with an asset and <see cref="LibraryBuildStatus.Done"/>
    /// counts as built even without a <see cref="DestinationPath"/>.
    /// </summary>
    public int? AudioAssetId { get; set; }
    public AudioAsset? AudioAsset { get; set; }

    /// <summary>
    /// The song was given a file the instance already stored for another account, and nothing was
    /// downloaded for it (<see cref="Download.StoredTrackReuse"/>). It then does not count towards its
    /// owner's daily downloads. Cleared when a download of the same file does arrive. Never shown to the
    /// owner: it would tell them that somebody else has the song.
    /// </summary>
    public bool ReusedStoredFile { get; set; }

    private string? _artist;
    public string? Artist
    {
        get => _artist;
        set
        {
            _artist = value;
            UpdateNormalizedArtistKey();
        }
    }

    private string? _albumArtist;
    public string? AlbumArtist
    {
        get => _albumArtist;
        set
        {
            _albumArtist = value;
            UpdateNormalizedArtistKey();
        }
    }

    private string? _album;
    public string? Album
    {
        get => _album;
        set
        {
            _album = value;
            NormalizedAlbumKey = TitleNormalizer.NormalizeForSearch(value);
        }
    }

    /// <summary>
    /// Normalized album-artist key (<see cref="TitleNormalizer.NormalizeForSearch"/> applied to
    /// <c>AlbumArtist ?? Artist</c>), matching <see cref="CanonicalAlbum.ArtistKey"/> so album queries
    /// can filter in PostgreSQL via a composite index instead of scanning the owner's library. Note:
    /// private-setter columns are omitted by <c>SongColumnSet</c>, so do not read them on
    /// light-projected entities.
    /// </summary>
    public string? NormalizedArtistKey { get; private set; } = string.Empty;

    /// <summary>
    /// Normalized album-title key (<see cref="TitleNormalizer.NormalizeForSearch"/> applied to
    /// <see cref="Album"/>), matching <see cref="CanonicalAlbum.AlbumKey"/>.
    /// </summary>
    public string? NormalizedAlbumKey { get; private set; } = string.Empty;

    /// <summary>
    /// Normalized artist-credit keys (<see cref="TitleNormalizer.NormalizeForSearch"/> applied to each
    /// ';'-separated entry of <see cref="Artists"/>), stored as PostgreSQL <c>text[]</c> with a GIN index
    /// so artist discography queries can match featured/multi-artist credits in SQL without scanning the library.
    /// </summary>
    public string[]? NormalizedArtistCredits { get; private set; } = [];

    /// <summary>
    /// Normalized track-title key (<see cref="TitleNormalizer.NormalizeForSearch"/> applied to
    /// <see cref="Title"/>), enabling indexed M3U <c>#EXTINF</c> candidate lookups in SQL. Note:
    /// private-setter columns are omitted by <c>SongColumnSet</c>, so do not read them on
    /// light-projected entities.
    /// </summary>
    public string? NormalizedTitleKey { get; private set; } = string.Empty;

    /// <summary>
    /// Lowercased <see cref="FileName"/> for indexed case-insensitive M3U filename and path-leaf
    /// candidate lookups in SQL.
    /// </summary>
    public string? NormalizedFileName { get; private set; } = string.Empty;

    /// <summary>
    /// Lowercased leaf segment of <see cref="DestinationPath"/> (or <c>null</c> when
    /// <see cref="DestinationPath"/> has no path segments), enabling indexed M3U path-suffix
    /// candidate lookups when a track's destination filename differs from <see cref="FileName"/>.
    /// </summary>
    public string? NormalizedDestinationFileName { get; private set; }

    private void UpdateNormalizedArtistKey() =>
        NormalizedArtistKey = TitleNormalizer.NormalizeForSearch(_albumArtist ?? _artist);

    /// <summary>
    /// Upper-cased first so names that are equal under <see cref="StringComparer.OrdinalIgnoreCase"/>, which
    /// the matcher compares with, always get the same key (Greek has two lowercase sigmas for one capital).
    /// </summary>
    internal static string ComputeNormalizedFileName(string? fileName) =>
        string.IsNullOrEmpty(fileName) ? string.Empty : fileName.ToUpperInvariant().ToLowerInvariant();

    internal static string? ComputeNormalizedPathLeaf(string? path)
    {
        var segments = M3uPlaylistParser.SplitNormalizedPathSegments(path);
        return segments.Count > 0 ? ComputeNormalizedFileName(segments[^1]) : null;
    }

    internal static string[] ComputeNormalizedArtistCredits(string? artists)
    {
        if (string.IsNullOrWhiteSpace(artists))
            return [];

        var parts = artists.Split(';');
        var unique = new HashSet<string>(StringComparer.Ordinal);
        List<string>? credits = null;
        foreach (var part in parts)
        {
            var normalized = TitleNormalizer.NormalizeForSearch(part);
            if (normalized.Length > 0 && unique.Add(normalized))
                (credits ??= new List<string>(parts.Length)).Add(normalized);
        }

        return credits is null ? [] : credits.ToArray();
    }

    /// <summary>
    /// A title tag has no length limit, but PostgreSQL refuses a B-tree entry over about 2,700 bytes, so an
    /// uncut key would fail the save (and the startup backfill, on every start). The key only narrows a search:
    /// whoever looks a title up cuts it the same way and then compares the whole title.
    /// </summary>
    public const int NormalizedTitleKeyMaxLength = 500;

    public static string ComputeNormalizedTitleKey(string? title)
    {
        var normalized = TitleNormalizer.NormalizeForSearch(title);
        if (normalized.Length <= NormalizedTitleKeyMaxLength)
            return normalized;
        // Never cut a surrogate pair in half: PostgreSQL rejects the lone half.
        var length = char.IsHighSurrogate(normalized[NormalizedTitleKeyMaxLength - 1])
            ? NormalizedTitleKeyMaxLength - 1
            : NormalizedTitleKeyMaxLength;
        return normalized[..length];
    }

    /// <summary>
    /// Recomputes <see cref="NormalizedArtistKey"/>, <see cref="NormalizedAlbumKey"/>,
    /// <see cref="NormalizedArtistCredits"/>, <see cref="NormalizedTitleKey"/>,
    /// <see cref="NormalizedFileName"/>, and <see cref="NormalizedDestinationFileName"/> from the
    /// current raw fields without marking those fields modified, so startup backfill populates legacy
    /// rows without triggering <c>RebuildOnMetadataChangeInterceptor</c>.
    /// </summary>
    public void RefreshNormalizedAlbumKeys()
    {
        NormalizedArtistKey = TitleNormalizer.NormalizeForSearch(_albumArtist ?? _artist);
        NormalizedAlbumKey = TitleNormalizer.NormalizeForSearch(_album);
        NormalizedArtistCredits = ComputeNormalizedArtistCredits(_artists);
        NormalizedTitleKey = ComputeNormalizedTitleKey(_title);
        NormalizedFileName = ComputeNormalizedFileName(_fileName);
        NormalizedDestinationFileName = ComputeNormalizedPathLeaf(_destinationPath);
    }

    private string? _title;
    public string? Title
    {
        get => _title;
        set
        {
            _title = value;
            NormalizedTitleKey = ComputeNormalizedTitleKey(value);
        }
    }
    public int? Year { get; set; }
    public int? TrackNumber { get; set; }

    private string? _artists;
    /// <summary>Discrete track-artist names, ';'-joined (incl. featured), display order. See <see cref="Metadata.MultiValue"/>.</summary>
    public string? Artists
    {
        get => _artists;
        set
        {
            _artists = value;
            NormalizedArtistCredits = ComputeNormalizedArtistCredits(value);
        }
    }

    /// <summary>Per-artist MusicBrainz IDs, ';'-joined, positionally aligned with <see cref="Artists"/>.</summary>
    public string? ArtistMusicBrainzIds { get; set; }

    public int? DiscNumber { get; set; }
    public int? TotalDiscs { get; set; }
    public int? TotalTracks { get; set; }

    /// <summary>
    /// Various-Artists / iTunes compilation flag. Drives the "Various Artists" album-artist
    /// substitution + COMPILATION tag at write time and the Various-Artists folder routing —
    /// the per-track <see cref="AlbumArtist"/> on the row stays the truthful primary.
    /// </summary>
    public bool IsCompilation { get; set; }

    /// <summary>MusicBrainz release-group primary type, lowercased (album|single|ep|broadcast|other).</summary>
    public string? ReleaseTypePrimary { get; set; }

    /// <summary>Full release type, ';'-joined lowercase primary + secondaries (e.g. "album; compilation").</summary>
    public string? ReleaseTypes { get; set; }

    // --- Descriptive metadata (enrichment-sourced; SpotiFLAC-inspired) ---
    //
    // Populated by the enrichment providers (chiefly MusicBrainz; Copyright from Spotify), never by the
    // scanner, so there is no captured-original to restore — ResetEnrichment nulls them like the other
    // enrichment-derived fields. All are ';'-joined multi-value where the tag is multi-valued (Genre),
    // otherwise a single value. Written to the destination file by TagLibLibraryTagWriter.

    /// <summary>Genres, ';'-joined multi-value (e.g. "Hip Hop; Rap"). See <see cref="Metadata.MultiValue"/>.</summary>
    public string? Genre { get; set; }

    /// <summary>Full release date as an ISO string (YYYY-MM-DD, or a partial "YYYY"/"YYYY-MM"); <see cref="Year"/> stays the coarse int form.</summary>
    public string? ReleaseDate { get; set; }

    /// <summary>Original (first) release date of the release-group, ISO string — the ORIGINALDATE tag; distinguishes a reissue from the first pressing.</summary>
    public string? OriginalReleaseDate { get; set; }

    /// <summary>Record label / publisher (album-level).</summary>
    public string? Label { get; set; }

    /// <summary>Label catalog number (album-level).</summary>
    public string? CatalogNumber { get; set; }

    /// <summary>Album barcode / UPC (album-level).</summary>
    public string? Upc { get; set; }

    /// <summary>Composer / songwriter credit (track-level).</summary>
    public string? Composer { get; set; }

    /// <summary>Copyright line — the © line, not the ℗ phonogram line (album-level).</summary>
    public string? Copyright { get; set; }

    /// <summary>Sort name for the display artist (ARTISTSORT), e.g. "Beatles, The".</summary>
    public string? ArtistSort { get; set; }

    /// <summary>Sort name for the album artist (ALBUMARTISTSORT).</summary>
    public string? AlbumArtistSort { get; set; }

    public int? DurationSeconds { get; set; }
    public int? DurationMs { get; set; }
    public required DateTime IndexedAtUtc { get; set; }

    /// <summary>
    /// When this track entered the collection — stamped ONCE, when the row is first created, and never
    /// rewritten afterwards. This is the field "recently added" views must sort on.
    ///
    /// The two timestamps that look like they'd do the job don't: <see cref="IndexedAtUtc"/> is bumped
    /// whenever the file changes on disk and gets re-indexed (an external tag edit is enough), and
    /// <see cref="LibraryBuiltAtUtc"/> is cleared by <see cref="ResetLibraryBuild"/> — which a re-index,
    /// a re-enrichment or a source upgrade all trigger. Either one makes an album the user has owned for
    /// years jump to the top of "recently added" for no reason the user can see.
    ///
    /// Seeded from <c>min(file mtime, index time)</c>: a first bulk import would otherwise collapse the
    /// whole back catalogue into one instant, whereas the filesystem usually still remembers roughly when
    /// each file arrived. The <c>min</c> keeps a bogus future mtime from winning.
    /// </summary>
    public DateTime? AcquiredAtUtc { get; set; }

    /// <summary>
    /// The acquisition stamp to seed a freshly created row with — see <see cref="AcquiredAtUtc"/>.
    /// </summary>
    public static DateTime SeedAcquiredAt(DateTime lastModifiedUtc, DateTime indexedAtUtc) =>
        lastModifiedUtc < indexedAtUtc ? lastModifiedUtc : indexedAtUtc;

    private string? _fingerprint;
    public string? Fingerprint
    {
        get => _fingerprint;
        set
        {
            _fingerprint = value;
            HasFingerprint = !string.IsNullOrEmpty(value);
        }
    }

    /// <summary>True when <see cref="Fingerprint"/> is non-empty. Stored as a boolean so list and
    /// stats queries never have to detoast the multi-kilobyte Chromaprint text column. Note:
    /// private-setter flags are omitted by <c>SongColumnSet</c>, so do not read them on
    /// light-projected entities.</summary>
    public bool HasFingerprint { get; private set; }

    /// <summary>
    /// Why fpcalc last failed on this file, with the <see cref="FileSizeBytes"/> and
    /// <see cref="LastModifiedUtc"/> it had then. The fingerprint sweep skips the row while both
    /// stamps still match, so an unreadable file is not retried on every API start; a changed file
    /// (a re-scan writes the new size and mtime) is retried. Cleared by a successful fingerprint.
    /// </summary>
    public string? FingerprintError { get; set; }
    public long? FingerprintFailedFileSizeBytes { get; set; }
    public DateTime? FingerprintFailedLastModifiedUtc { get; set; }

    public void MarkFingerprintFailed(string? reason)
    {
        FingerprintError = Truncate(string.IsNullOrWhiteSpace(reason) ? "fpcalc failed" : reason, MaxErrorLength);
        FingerprintFailedFileSizeBytes = FileSizeBytes;
        FingerprintFailedLastModifiedUtc = LastModifiedUtc;
    }

    public void ClearFingerprintFailure()
    {
        FingerprintError = null;
        FingerprintFailedFileSizeBytes = null;
        FingerprintFailedLastModifiedUtc = null;
    }
    public int? Bitrate { get; set; }

    /// <summary>ReplayGain 2.0 / Opus R128 track loudness adjustment in dB (relative to -18 LUFS).</summary>
    public double? ReplayGainTrackGain { get; set; }

    /// <summary>ReplayGain track sample peak (linear amplitude, typically 0..1+).</summary>
    public double? ReplayGainTrackPeak { get; set; }

    /// <summary>ReplayGain 2.0 / Opus R128 album loudness adjustment in dB (relative to -18 LUFS).</summary>
    public double? ReplayGainAlbumGain { get; set; }

    /// <summary>ReplayGain album sample peak (linear amplitude, typically 0..1+).</summary>
    public double? ReplayGainAlbumPeak { get; set; }

    /// <summary>
    /// True when the scanner found album artwork for this track — either embedded in the file
    /// or as a sibling <c>cover/folder/front.*</c> image in the source directory (Navidrome's
    /// resolution order). A fact about the file, refreshed on each re-scan; orthogonal to the
    /// enrichment/build lifecycle. The actual bytes are resolved on demand by the cover endpoint
    /// and the library builder, never persisted.
    /// </summary>
    public bool HasCoverArt { get; set; }

    /// <summary>
    /// When a cover was last written into this song's destination album folder (an external fetch,
    /// a Spotify upgrade, the build's copy from the source). Only there to move the cover URL's
    /// <c>?v=</c> (<see cref="Artwork.CoverVersionStamp"/>): a replaced <c>cover.jpg</c> changes no
    /// other column, and a cover URL whose version matches is cached by browsers as immutable.
    /// </summary>
    public DateTime? CoverUpdatedAtUtc { get; set; }

    // --- Duplicate detection ---

    public bool IsDuplicate { get; set; }
    public int? DuplicateOfId { get; set; }

    /// <summary>
    /// Which component set <see cref="IsDuplicate"/>. Duplicate detection clears only the flags it
    /// set itself: clearing the library builder's path and track-position collision flags made the
    /// two oscillate, and left the rows reading as not-duplicates between a detection run and the
    /// next build. Meaningless while <see cref="IsDuplicate"/> is false.
    /// </summary>
    public DuplicateFlagOwner DuplicateFlaggedBy { get; set; }
    public SongMetadata? DuplicateOf { get; set; }

    /// <summary>
    /// When set, the user explicitly chose this song as the keeper of its duplicate group.
    /// Detection re-runs rank a pinned song above any automatic quality election so a manual
    /// choice is never overturned. Cleared on re-fingerprint (the audio identity changed).
    /// </summary>
    public DateTime? DuplicateKeeperPinnedAtUtc { get; set; }

    private string? _isrc;
    public string? Isrc
    {
        get => _isrc;
        set
        {
            _isrc = value;
            NormalizedIsrc = ProviderIdentity.NormalizeIsrcOrNull(value);
        }
    }

    /// <summary>
    /// Normalized <see cref="Isrc"/> (trimmed, uppercased, hyphens removed; null when blank) so
    /// cross-tenant lookups can use a partial B-tree index instead of transforming <see cref="Isrc"/> in SQL.
    /// </summary>
    public string? NormalizedIsrc { get; private set; }

    /// <summary>
    /// Recomputes <see cref="NormalizedIsrc"/> from <see cref="Isrc"/> without marking <see cref="Isrc"/>
    /// modified, so startup backfill populates legacy rows without triggering metadata-change rebuilds.
    /// </summary>
    public void RefreshNormalizedIsrc() =>
        NormalizedIsrc = ProviderIdentity.NormalizeIsrcOrNull(_isrc);

    public string? MusicBrainzId { get; set; }
    public string? MusicBrainzReleaseId { get; set; }
    public string? MusicBrainzReleaseGroupId { get; set; }
    public string? AlbumArtistMusicBrainzId { get; set; }
    public string? SpotifyId { get; set; }
    public string? AcoustIdTrackId { get; set; }
    public string? LrclibId { get; set; }
    public EnrichmentStatus EnrichmentStatus { get; set; } = EnrichmentStatus.Pending;
    public string? MatchedBy { get; set; }
    public double? MatchConfidence { get; set; }
    public string? MatchWarnings { get; set; }
    public DateTime? EnrichedAtUtc { get; set; }
    public DateTime? EnrichmentLastAttemptedAtUtc { get; set; }
    public string? EnrichmentError { get; set; }

    /// <summary>
    /// The <see cref="Enrichment.EnrichmentAlgorithm.CurrentVersion"/> this row was last processed under.
    /// Stamped by the orchestrator on every terminal verdict; rows in NeedsReview/Failed whose value is
    /// behind the current version are auto-re-enriched by the startup sweep when the algorithm changes.
    /// Defaults to 0 so pre-versioning rows are picked up on the first bump.
    /// </summary>
    public int LastEnrichmentAlgorithmVersion { get; set; }

    /// <summary>
    /// When the album split healer last corrected this row's album identity. From then on the album is
    /// the healer's: enrichment fills its empty album fields but never overwrites them, or a re-applied
    /// match would undo the correction, requeue the build, and the next heal would correct it back.
    /// Cleared by <see cref="ResetEnrichment"/>.
    /// </summary>
    public DateTime? AlbumIdentityHealedAtUtc { get; set; }

    /// <summary>
    /// When set, the user has explicitly approved/locked this song's match. The enrichment
    /// pipeline skips it and <see cref="ResetEnrichment"/> is a no-op unless forced, so a
    /// re-scan can never silently undo a curated decision.
    /// </summary>
    public bool IsManuallyApproved { get; set; }
    public DateTime? ManuallyApprovedAtUtc { get; set; }

    public bool OriginalMetadataCaptured { get; set; }
    public string? OriginalArtist { get; set; }
    public string? OriginalAlbumArtist { get; set; }
    public string? OriginalAlbum { get; set; }
    public string? OriginalTitle { get; set; }
    public int? OriginalYear { get; set; }
    public int? OriginalTrackNumber { get; set; }
    public string? OriginalIsrc { get; set; }
    public string? OriginalMusicBrainzId { get; set; }
    public string? OriginalSpotifyId { get; set; }
    public string? OriginalArtists { get; set; }
    public int? OriginalDiscNumber { get; set; }
    public int? OriginalTotalDiscs { get; set; }
    public int? OriginalTotalTracks { get; set; }
    public bool OriginalIsCompilation { get; set; }
    public string? OriginalReleaseTypePrimary { get; set; }
    public string? OriginalReleaseTypes { get; set; }
    public DateTime? OriginalMetadataCapturedAtUtc { get; set; }
    public bool IsUnreleased { get; set; }
    public LibraryBuildStatus LibraryBuildStatus { get; set; } = LibraryBuildStatus.Pending;
    public DateTime? LibraryBuiltAtUtc { get; set; }
    public DateTime? LibraryBuildLastAttemptedAtUtc { get; set; }
    /// <summary>
    /// Consecutive failed library-build attempts. Incremented by <see cref="MarkBuildFailed"/> and
    /// reset to zero on a successful build or any reset/requeue. Once it reaches
    /// <c>MaxLibraryBuildAttempts</c> the build query quarantines the row so a persistently
    /// un-writable file can't loop the builder forever (issue #239).
    /// </summary>
    public int LibraryBuildAttempts { get; set; }
    public string? LibraryBuildError { get; set; }
    private string? _destinationPath;
    public string? DestinationPath
    {
        get => _destinationPath;
        set
        {
            _destinationPath = value;
            NormalizedDestinationFileName = ComputeNormalizedPathLeaf(value);
        }
    }
    public string? PreviousDestinationPath { get; set; }

    /// <summary>
    /// When the staged copy under <c>MusicEnricher:DownloadDirectory</c> was deleted after the
    /// destination copy had been verified (see <c>Download.StagedSourceReleaseService</c>). From then
    /// on <see cref="DestinationPath"/> — or <see cref="PreviousDestinationPath"/> while a rebuild is
    /// in flight — is the only copy of the audio. <see cref="SourcePath"/> is deliberately kept
    /// verbatim: it is the unique key, the origin derivation (<see cref="Library.SongOriginResolver"/>)
    /// and the wishlist link (<see cref="WishlistItem.DownloadedFilePath"/>) all depend on the string.
    /// The scanner skips released rows in deletion reconciliation and the builder copies from
    /// <see cref="ReadableAudioPath"/>. Cleared when a new source file arrives at the path
    /// (<see cref="ApplySourceUpgrade"/>, or the scanner re-indexing a reappeared file).
    /// </summary>
    public DateTime? SourceReleasedAtUtc { get; set; }

    public bool IsSourceReleased => SourceReleasedAtUtc.HasValue;

    /// <summary>
    /// The on-disk file that currently holds this track's audio: the source while it exists, else
    /// the destination copy (or the pre-rebuild destination) once the staged source was released.
    /// Null only for a released row that lost its destination too.
    /// </summary>
    public string? ReadableAudioPath =>
        IsSourceReleased ? (DestinationPath ?? PreviousDestinationPath) : SourcePath;

    public void MarkSourceReleased() => SourceReleasedAtUtc = DateTime.UtcNow;

    public void ClearSourceRelease() => SourceReleasedAtUtc = null;

    /// <summary>
    /// JSON snapshot of the tag set last physically written to the destination file (a serialized
    /// <see cref="Library.WrittenTagSet"/>). Each successful build diffs the about-to-be-written tags
    /// against this to emit <see cref="LibraryWriteEvent"/>s with accurate "since last time" old values,
    /// then overwrites it. Null until the first write; a re-fingerprint clears it.
    /// </summary>
    public string? LastWrittenTagsJson { get; set; }
    public DateTime? LastWrittenAtUtc { get; set; }

    public DateTime? DeletedAtUtc { get; set; }

    // --- Listening signals (user data, not pipeline state) ---
    //
    // Deliberately absent from RebuildOnMetadataChangeInterceptor.TagRelevantProperties and never
    // touched by ResetEnrichment/RequeueForRetag: a like or play must survive re-enrichment and
    // re-builds, and must never re-tag the destination file.

    /// <summary>
    /// Whether the owner asked for this track or the app added it to complete an album. Written when a
    /// wishlist item is linked to its song: by the index in the save that creates the row, and by
    /// <c>WishlistDownloadProcessor.LinkDownloadedItemsAsync</c> for links made later — never by enrichment. This is the authoritative fact the "My music" view
    /// filters on; <see cref="Library.SongOriginResolver"/>'s derived origin is display-only and can
    /// lose the link (soft-delete, upgrade merge, wishlist deletion), which is exactly why this is a
    /// column and not another derivation.
    /// </summary>
    public SongAcquisitionIntent AcquisitionIntent { get; set; } = SongAcquisitionIntent.Explicit;

    /// <summary>When the user liked this song; null = not liked. Doubles as the "recently liked" sort key.</summary>
    public DateTime? LikedAtUtc { get; set; }

    public int PlayCount { get; set; }
    public DateTime? LastPlayedAtUtc { get; set; }

    // --- Navidrome like sync (two-way with Subsonic "starred") ---
    //
    // Sync bookkeeping for keeping LikedAtUtc in sync with a Navidrome server. Like the like itself,
    // these survive re-enrichment/rebuilds and never re-tag the destination file.

    /// <summary>
    /// The liked state agreed with Navidrome at the last successful reconcile — the base of the
    /// three-way merge that tells a local like/unlike apart from a remote one. Null until the song has
    /// ever participated in a like sync.
    /// </summary>
    public bool? LikeLastSyncedValue { get; set; }

    /// <summary>
    /// Normalized Navidrome server + username (<c>baseUrl|username</c>) that
    /// <see cref="LikeLastSyncedValue"/> and <see cref="NavidromeSongId"/> belong to. When Navidrome
    /// switches to another server or account, any row synced to a different target is treated as
    /// having no merge base so missing stars on the new account never remove local likes.
    /// </summary>
    public string? LikeLastSyncedTarget { get; set; }

    /// <summary>
    /// Cached Navidrome (Subsonic) <c>media_file</c> id, resolved during sync by path/MBID/fuzzy
    /// match. An optimization for star/unstar; the reconciler re-resolves it when null.
    /// </summary>
    public string? NavidromeSongId { get; set; }

    /// <summary>Whether this song is liked — the boolean view of <see cref="LikedAtUtc"/> the like sync uses.</summary>
    public bool IsLiked => LikedAtUtc is not null;

    /// <summary>
    /// Sets or clears the like, stamping <see cref="LikedAtUtc"/> when it flips to liked and clearing it
    /// when it flips to unliked. Idempotent (keeps the existing timestamp). Returns true when the liked
    /// state actually changed. Used by the like sync's Navidrome → MH pull direction.
    /// </summary>
    public bool SetLiked(bool liked)
    {
        if (liked == IsLiked) return false;
        LikedAtUtc = liked ? DateTime.UtcNow : null;
        return true;
    }

    /// <summary>Records the like value the sync has reconciled with Navidrome (the merge base).</summary>
    public void MarkLikeSynced(bool liked, string? target = null)
    {
        LikeLastSyncedValue = liked;
        if (target is not null)
            LikeLastSyncedTarget = target;
    }

    // --- Provider attempts ---

    public ICollection<SongProviderAttempt> ProviderAttempts { get; set; } = new List<SongProviderAttempt>();

    /// <summary>The optional YouTube music video attached to this song (one per song).</summary>
    public SongMusicVideo? MusicVideo { get; set; }

    // --- Lyrics ---

    private string? _plainLyrics;
    public string? PlainLyrics
    {
        get => _plainLyrics;
        set
        {
            _plainLyrics = value;
            HasPlainLyrics = !string.IsNullOrEmpty(value);
            HasNonBlankPlainLyrics = !string.IsNullOrWhiteSpace(value);
        }
    }

    private string? _syncedLyrics;
    public string? SyncedLyrics
    {
        get => _syncedLyrics;
        set
        {
            _syncedLyrics = value;
            HasSyncedLyrics = !string.IsNullOrEmpty(value);
            HasNonBlankSyncedLyrics = !string.IsNullOrWhiteSpace(value);
        }
    }

    /// <summary>Stored presence flags for <see cref="PlainLyrics"/> and <see cref="SyncedLyrics"/>
    /// so <c>GET /songs</c> never has to detoast the lyric text columns in PostgreSQL.</summary>
    public bool HasPlainLyrics { get; private set; }
    public bool HasSyncedLyrics { get; private set; }
    public bool HasNonBlankPlainLyrics { get; private set; }
    public bool HasNonBlankSyncedLyrics { get; private set; }

    /// <summary>Which service the stored <see cref="PlainLyrics"/>/<see cref="SyncedLyrics"/> came from.</summary>
    public LyricsOrigin LyricsOrigin { get; set; } = LyricsOrigin.Lrclib;

    /// <summary>Genius's id for the page the lyrics were read from; set only while <see cref="LyricsOrigin"/> is Genius.</summary>
    public int? GeniusSongId { get; set; }

    public bool? IsInstrumental { get; set; }
    public LyricsStatus LyricsStatus { get; set; } = LyricsStatus.NotFetched;

    /// <summary>When LRCLIB was last queried for this song (any outcome). Diagnostics only.</summary>
    public DateTime? LyricsLastAttemptedAtUtc { get; set; }

    /// <summary>
    /// How many times LRCLIB has been queried for this song. Drives the exponential backoff between
    /// re-checks so a track LRCLIB genuinely doesn't carry is asked about ever more rarely.
    /// </summary>
    public int LyricsFetchAttempts { get; set; }

    /// <summary>
    /// When this song may be re-queried against LRCLIB, or null when it never should be. LRCLIB is a
    /// community database that grows over time: a track that 404'd (or that only had unsynced lyrics)
    /// when we first asked may have gained an LRC since, and nothing else in the pipeline would ever
    /// ask again — the backfill sweep only covers <see cref="LyricsStatus.NotFetched"/>. Set by
    /// <see cref="ScheduleLyricsRecheck"/> on every attempt; the SQL mirror of the eligibility rule
    /// lives in <c>EnrichmentQueries.WhereReadyForLyricsRecheck</c>.
    /// </summary>
    public DateTime? LyricsNextRecheckAfterUtc { get; set; }

    /// <summary>
    /// When the official lyric text (<see cref="PlainLyrics"/>, or a new <see cref="SyncedLyrics"/>) last
    /// changed. It names a version of the text: <see cref="TranscriptionWordsStampUtc"/> holds the version a transcription was made for,
    /// and while the two differ the timing sweep transcribes the song again to align the new words. Null on
    /// rows whose text predates the column. Set through <see cref="SetOfficialLyricsText"/>.
    /// </summary>
    public DateTime? LyricsTextChangedAtUtc { get; set; }

    // --- AI lyrics transcription (experimental; stored SEPARATELY from the LRCLIB lyrics above) ---
    //
    // An AI transcription of the song's audio (OpenAI whisper-1) kept apart from SyncedLyrics/PlainLyrics
    // so it never clobbers the curated LRCLIB lyrics and the UI can show the two side-by-side. These
    // fields are deliberately NOT in RebuildOnMetadataChangeInterceptor.TagRelevantProperties — storing a
    // transcription must never re-tag the destination file (the transcript is for comparison, not the file).

    private string? _transcribedSyncedLyrics;
    public string? TranscribedSyncedLyrics
    {
        get => _transcribedSyncedLyrics;
        set
        {
            _transcribedSyncedLyrics = value;
            UpdateHasTranscribedLyrics();
        }
    }

    private string? _transcribedPlainLyrics;
    public string? TranscribedPlainLyrics
    {
        get => _transcribedPlainLyrics;
        set
        {
            _transcribedPlainLyrics = value;
            UpdateHasTranscribedLyrics();
        }
    }

    /// <summary>True when either transcribed lyrics column is non-empty. Stored so <c>GET /songs</c>
    /// never has to detoast AI lyric blobs.</summary>
    public bool HasTranscribedLyrics { get; private set; }

    private void UpdateHasTranscribedLyrics() =>
        HasTranscribedLyrics = !string.IsNullOrEmpty(_transcribedSyncedLyrics)
            || !string.IsNullOrEmpty(_transcribedPlainLyrics);
    public TranscriptionStatus TranscriptionStatus { get; set; } = TranscriptionStatus.NotRequested;
    public DateTime? TranscribedAtUtc { get; set; }

    /// <summary>
    /// The <see cref="LyricsTextChangedAtUtc"/> of the official words the last transcription attempt was made
    /// for (null when the song had none, or they predate the column). Compared for equality, never order: a
    /// lyrics re-check that saves after a transcription computed its own timestamp before it, so "newer than
    /// the transcription" would miss it.
    /// </summary>
    public DateTime? TranscriptionWordsStampUtc { get; set; }

    public string? TranscriptionModel { get; set; }
    public string? TranscriptionError { get; set; }

    /// <summary>
    /// Which lyrics the app's synced viewer shows when both an LRCLIB version and an AI transcription
    /// exist — a display preference the user sets from the side-by-side comparison. Defaults to the
    /// curated LRCLIB version. Display-only: it never changes what is embedded into the destination file
    /// (so it is intentionally absent from <c>RebuildOnMetadataChangeInterceptor.TagRelevantProperties</c>).
    /// </summary>
    public PreferredLyricsSource PreferredLyricsSource { get; set; } = PreferredLyricsSource.Lrclib;

    /// <summary>
    /// The lyrics that are canonical for display AND embedded into the destination file: the AI
    /// transcription when the user chose it via <see cref="PreferredLyricsSource"/> (and it exists),
    /// otherwise the LRCLIB version. Computed (not mapped) and non-destructive — both versions are kept,
    /// so the choice can be switched at any time and the file re-tagged accordingly.
    /// </summary>
    public string? EffectiveSyncedLyrics =>
        PreferredLyricsSource == PreferredLyricsSource.Transcribed && LyricsStatus != LyricsStatus.Instrumental
            && !string.IsNullOrWhiteSpace(TranscribedSyncedLyrics)
            ? TranscribedSyncedLyrics
            : SyncedLyrics;

    public string? EffectivePlainLyrics =>
        PreferredLyricsSource == PreferredLyricsSource.Transcribed && LyricsStatus != LyricsStatus.Instrumental
            && !string.IsNullOrWhiteSpace(TranscribedPlainLyrics)
            ? TranscribedPlainLyrics
            : PlainLyrics;

    /// <summary>
    /// The lyrics read-only display surfaces (the public share page) present — mirrors the in-app
    /// viewer: the AI transcription when the user chose it via <see cref="PreferredLyricsSource"/>
    /// OR when it is the only version that exists (the usual reason to transcribe is that LRCLIB
    /// had nothing), otherwise the LRCLIB version. The source is picked as a whole so one
    /// version's synced lines are never mixed with the other's plain text. Unlike
    /// <see cref="EffectiveSyncedLyrics"/> this never affects what is embedded into files.
    /// </summary>
    public string? DisplaySyncedLyrics => UseTranscribedForDisplay ? TranscribedSyncedLyrics : SyncedLyrics;

    public string? DisplayPlainLyrics => UseTranscribedForDisplay ? TranscribedPlainLyrics : PlainLyrics;

    /// <summary>
    /// Whether the share page and other read-only surfaces say "Instrumental": LRCLIB says so, or the AI heard
    /// no singing and there are no words to show. The AI's mark never hides words the song has gained.
    /// </summary>
    public bool ShowsAsInstrumental => ComputeShowsAsInstrumental(
        LyricsStatus,
        IsInstrumental,
        hasDisplayWords: !string.IsNullOrWhiteSpace(DisplaySyncedLyrics) || !string.IsNullOrWhiteSpace(DisplayPlainLyrics));

    /// <summary>Whether read-only surfaces show the AI transcription rather than the LRCLIB version.</summary>
    /// <remarks>Never for a song LRCLIB calls instrumental: its verdict outranks an earlier transcript.</remarks>
    public bool UseTranscribedForDisplay => ComputeUseTranscribedForDisplay(
        LyricsStatus,
        hasTranscribedWords: !string.IsNullOrWhiteSpace(TranscribedSyncedLyrics) || !string.IsNullOrWhiteSpace(TranscribedPlainLyrics),
        PreferredLyricsSource,
        hasOfficialWords: !string.IsNullOrWhiteSpace(SyncedLyrics) || !string.IsNullOrWhiteSpace(PlainLyrics));

    /// <summary>The display rule in one place, as a static so a projection reaches the player's verdict.</summary>
    public static bool ComputeUseTranscribedForDisplay(
        LyricsStatus status, bool hasTranscribedWords, PreferredLyricsSource preferred, bool hasOfficialWords)
        => status != LyricsStatus.Instrumental
            && hasTranscribedWords
            && (preferred == PreferredLyricsSource.Transcribed || !hasOfficialWords);

    public static bool ComputeShowsAsInstrumental(LyricsStatus status, bool? isInstrumental, bool hasDisplayWords)
        => status == LyricsStatus.Instrumental || (isInstrumental == true && !hasDisplayWords);

    /// <summary>
    /// True when the stored transcription carries the song's <b>official</b> lyric text re-timed against
    /// the audio (a successful forced/LLM alignment to the LRCLIB words) rather than the AI's own guess at
    /// the words. This is the single bit that separates an <i>AI enhanced</i> lyric from an <i>AI generated</i>
    /// one, so it is persisted rather than recomputed — the alignment inputs (Whisper's word clock) are gone
    /// once the request ends. See <see cref="LyricsProvenance"/>.
    /// </summary>
    public bool TranscriptionAlignedToReference { get; set; }

    /// <summary>
    /// The line timer's per-line result for the official <see cref="SyncedLyrics"/> from the last transcription:
    /// which lines were heard, when, and on what evidence (<see cref="Enrichment.StoredLineTiming"/>, as JSON).
    /// Kept apart from the LRC and never written into it or into the file. Replaced by every transcription,
    /// cleared with it, and ignored once the LRC's lines change.
    /// </summary>
    public string? LyricsLineTimingJson { get; set; }

    // --- Lyrics timing validation ---
    //
    // LRCLIB is a community database keyed on track name; its /api/search fallback can return an LRC that
    // belongs to a DIFFERENT recording of the same song (a live cut, a sped-up edit, an extended mix), whose
    // timestamps are wildly wrong for our audio. These columns record whether a stored LRC's timing has been
    // checked against the track, and what the check concluded. Display-only — a Suspect verdict never hides
    // the lyrics, it only labels them and queues the AI probe.

    /// <summary>The track length LRCLIB reported for the matched entry, in seconds. Null before the fix landed.</summary>
    public double? LrclibDurationSeconds { get; set; }

    public LyricsSyncStatus LyricsSyncStatus { get; set; } = LyricsSyncStatus.NotChecked;

    /// <summary>Short human-readable reason for a non-Ok verdict, e.g. "lyrics run 48s past the end of the track".</summary>
    public string? LyricsSyncIssue { get; set; }

    public DateTime? LyricsSyncCheckedAtUtc { get; set; }

    /// <summary>
    /// The constant shift the AI probe measured and applied to <see cref="SyncedLyrics"/>, in milliseconds
    /// (positive = the stored LRC was running early and every line was pushed later). Non-null means the
    /// displayed LRCLIB lyrics carry AI-derived timing, which is what makes them <i>AI enhanced</i>.
    /// </summary>
    public int? LyricsSyncOffsetMs { get; set; }

    /// <summary>
    /// When the probe last shifted <see cref="SyncedLyrics"/> by <see cref="LyricsSyncOffsetMs"/>. Unlike
    /// <see cref="LyricsSyncCheckedAtUtc"/>, a later verdict ("verify timing") leaves it alone, so it dates the
    /// shift itself. Null on a shift from before this column existed.
    /// </summary>
    public DateTime? LyricsSyncShiftedAtUtc { get; set; }

    /// <summary>
    /// Which version of the timing probe (<see cref="Enrichment.LyricsTimingProbe.ShiftVersion"/>) shifted
    /// <see cref="SyncedLyrics"/>; after more than one shift, the oldest of them, since the offset holds them all.
    /// It tells the shifts of a probe found to shift wrongly apart from those of the one that replaced it, which
    /// their times cannot while both run side by side during a deploy. Null on a shift from before this column
    /// existed.
    /// </summary>
    public int? LyricsSyncShiftProbeVersion { get; set; }

    /// <summary>Fraction of probed reference words the transcript agreed with, 0-1. Diagnostics + label confidence.</summary>
    public double? LyricsSyncConfidence { get; set; }

    /// <summary>How many times the paid AI timing probe has run for this song. Bounds the retry on a Suspect row.</summary>
    public int LyricsSyncProbeAttempts { get; set; }

    /// <summary>
    /// How much AI is in the lyrics the app is showing right now — the value the badge in the web player,
    /// the share page and the Android viewer renders. Derived, never stored, so a preferred-source flip or a
    /// re-fetch can never leave a stale label behind.
    /// </summary>
    public LyricsProvenance LyricsProvenance => ComputeLyricsProvenance(
        UseTranscribedForDisplay,
        TranscriptionAlignedToReference,
        !string.IsNullOrWhiteSpace(SyncedLyrics),
        LyricsSyncOffsetMs);

    /// <summary>
    /// The provenance rule in one place, as a static so a projection that never materialises the entity
    /// (the songs list) reaches the same verdict as the entity itself.
    ///
    /// Note the asymmetry, which is deliberate: an AI transcription we could NOT align to the official
    /// lyrics is reported as fully AI-generated, because its words are the machine's guess. Anything else
    /// the AI touched only moved timestamps, and the words stayed human.
    /// </summary>
    public static LyricsProvenance ComputeLyricsProvenance(
        bool showingTranscription, bool alignedToReference, bool hasSyncedLyrics, int? syncOffsetMs)
        => showingTranscription
            ? (alignedToReference ? LyricsProvenance.AiEnhanced : LyricsProvenance.AiGenerated)
            : syncOffsetMs is not null && hasSyncedLyrics
                ? LyricsProvenance.AiEnhanced
                : LyricsProvenance.Human;

    // --- AI lyrics pronunciation + translation (generated on demand from the display lyrics) ---
    //
    // An LLM-generated romanization/pronunciation guide (Arabizi for Arabic, pinyin, romaji, phonetic
    // respelling for Latin-script languages) and English translation, kept line-aligned with the lyrics
    // they were generated from so the viewer can stack them under the original. Display-only: these
    // fields are deliberately NOT in RebuildOnMetadataChangeInterceptor.TagRelevantProperties and must
    // never re-tag the destination file.

    public string? RomanizedSyncedLyrics { get; set; }
    public string? RomanizedPlainLyrics { get; set; }
    public string? TranslatedSyncedLyrics { get; set; }
    public string? TranslatedPlainLyrics { get; set; }

    /// <summary>Dominant lyrics language detected during translation (ISO 639-1, e.g. "ar", "es", "en").</summary>
    public string? DetectedLyricsLanguage { get; set; }

    public LyricsTranslationStatus LyricsTranslationStatus { get; set; } = LyricsTranslationStatus.NotRequested;
    public DateTime? LyricsTranslatedAtUtc { get; set; }
    public string? LyricsTranslationModel { get; set; }
    public string? LyricsTranslationError { get; set; }

    /// <summary>
    /// Fingerprint (<see cref="ComputeLyricsFingerprint"/>) of the lyrics the translation was generated
    /// from. When the display lyrics later change (a re-transcription, a preferred-source flip), the
    /// stored translation describes the OLD text — <see cref="IsLyricsTranslationStale"/> flags that so
    /// the UI can regenerate instead of stacking mismatched lines.
    /// </summary>
    public string? LyricsTranslationSourceHash { get; set; }

    /// <summary>The lyrics a translation would be generated from right now (synced preferred).</summary>
    public string? CurrentLyricsForTranslation =>
        !string.IsNullOrWhiteSpace(DisplaySyncedLyrics) ? DisplaySyncedLyrics : DisplayPlainLyrics;

    /// <summary>True when a completed translation no longer matches the current display lyrics.</summary>
    public bool IsLyricsTranslationStale =>
        LyricsTranslationStatus == LyricsTranslationStatus.Completed
        && LyricsTranslationSourceHash is not null
        && ComputeLyricsFingerprint(CurrentLyricsForTranslation) != LyricsTranslationSourceHash;

    public static string? ComputeLyricsFingerprint(string? lyrics)
    {
        if (string.IsNullOrWhiteSpace(lyrics))
            return null;
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(lyrics.Trim()));
        return Convert.ToHexString(bytes);
    }

    // --- Guard properties ---

    public bool IsDeleted => DeletedAtUtc.HasValue;

    public bool IsReadyForEnrichment =>
        !IsDeleted
        && EnrichmentStatus == EnrichmentStatus.Pending
        && (
            (!string.IsNullOrWhiteSpace(Fingerprint) && DurationSeconds is not null)
            || (!string.IsNullOrWhiteSpace(Artist) && !string.IsNullOrWhiteSpace(Title))
            || !string.IsNullOrWhiteSpace(Isrc));

    public bool IsReadyForBuild =>
        !IsDeleted
        && !IsDuplicate
        && EnrichmentStatus == EnrichmentStatus.Matched
        && LibraryBuildStatus != LibraryBuildStatus.Done
        // Hold a fresh build until the lyrics fetch has resolved, so the file is tagged with lyrics in
        // one pass (enrichment commits Matched before the lyrics fetch returns). Tracks that can't be
        // searched for lyrics (no title/artist) aren't held. The builder additionally bounds this wait
        // by time (LyricsBeforeBuildWaitMinutes) so a never-fetched match — e.g. a manual approval —
        // still builds; that time relaxation lives in LibraryBuildQuery, not this pure predicate.
        && (LyricsStatus != LyricsStatus.NotFetched || !IsReadyForLyricsFetch);

    public string TrackLabel => FormatTrackLabel(Artist, Title, FileName);

    internal static string FormatTrackLabel(string? artist, string? title, string fileName)
    {
        var displayArtist = string.IsNullOrWhiteSpace(artist) ? "<unknown-artist>" : artist;
        var displayTitle = string.IsNullOrWhiteSpace(title) ? "<unknown-title>" : title;
        return $"{displayArtist} - {displayTitle} [{fileName}]";
    }

    // --- Enrichment lifecycle ---

    public void RecordEnrichmentAttempt()
    {
        EnrichmentLastAttemptedAtUtc = DateTime.UtcNow;
    }

    public void CaptureOriginalMetadata()
    {
        if (OriginalMetadataCaptured) return;

        OriginalMetadataCaptured = true;
        OriginalArtist = Artist;
        OriginalAlbumArtist = AlbumArtist;
        OriginalAlbum = Album;
        OriginalTitle = Title;
        OriginalYear = Year;
        OriginalTrackNumber = TrackNumber;
        OriginalIsrc = Isrc;
        OriginalMusicBrainzId = MusicBrainzId;
        OriginalSpotifyId = SpotifyId;
        OriginalArtists = Artists;
        OriginalDiscNumber = DiscNumber;
        OriginalTotalDiscs = TotalDiscs;
        OriginalTotalTracks = TotalTracks;
        OriginalIsCompilation = IsCompilation;
        OriginalReleaseTypePrimary = ReleaseTypePrimary;
        OriginalReleaseTypes = ReleaseTypes;
        OriginalMetadataCapturedAtUtc = DateTime.UtcNow;
    }

    public void RestoreOriginalMetadata()
    {
        if (!OriginalMetadataCaptured) return;

        Artist = OriginalArtist;
        AlbumArtist = OriginalAlbumArtist;
        Album = OriginalAlbum;
        Title = OriginalTitle;
        Year = OriginalYear;
        TrackNumber = OriginalTrackNumber;
        Isrc = OriginalIsrc;
        MusicBrainzId = OriginalMusicBrainzId;
        SpotifyId = OriginalSpotifyId;
        Artists = OriginalArtists;
        DiscNumber = OriginalDiscNumber;
        TotalDiscs = OriginalTotalDiscs;
        TotalTracks = OriginalTotalTracks;
        IsCompilation = OriginalIsCompilation;
        ReleaseTypePrimary = OriginalReleaseTypePrimary;
        ReleaseTypes = OriginalReleaseTypes;
    }

    /// <summary>
    /// Applies build-time canonical-album corrections to this row so the app view and the on-disk tags
    /// agree on one album: the unified album-artist, album title/year and the canonical track/disc
    /// number. Used when an album's tracks were each enriched against a different release/provider and
    /// so carry inconsistent album-artist spellings / years / track numbers; the canonical
    /// (multi-provider) tracklist is the source of truth. Reversible — captures originals first, so
    /// <see cref="ResetEnrichment"/> with <c>restoreOriginal</c> restores them. Deliberately does NOT
    /// touch <see cref="EnrichmentStatus"/>, <see cref="EnrichedAtUtc"/>, <see cref="MatchConfidence"/>
    /// or any grade, so it never triggers re-enrichment or an auto-regrade (grade staleness stays
    /// opt-in). Returns the field-level changes it made (empty when nothing changed) so the caller can
    /// record them in the change log.
    /// </summary>
    public IReadOnlyList<(string Field, string? OldValue, string? NewValue)> ApplyCanonicalCorrection(
        string? album, string? albumArtist, int? year, int? trackNumber, int? discNumber)
    {
        var changes = new List<(string, string?, string?)>();
        CaptureOriginalMetadata();

        if (!string.IsNullOrWhiteSpace(album) && !string.Equals(album, Album, StringComparison.Ordinal))
        {
            changes.Add((nameof(Album), Album, album));
            Album = album;
        }

        // Album-artist is an album-level field; a divergent per-track spelling (one provider's
        // "Lauryn Hill" vs another's "Ms. Lauryn Hill") splits the album across destination folders.
        if (!string.IsNullOrWhiteSpace(albumArtist) && !string.Equals(albumArtist, AlbumArtist, StringComparison.Ordinal))
        {
            changes.Add((nameof(AlbumArtist), AlbumArtist, albumArtist));
            AlbumArtist = albumArtist;
        }

        if (year is > 0 && year != Year)
        {
            changes.Add((nameof(Year), Year?.ToString(), year.Value.ToString()));
            Year = year;
        }

        if (trackNumber is > 0 && trackNumber != TrackNumber)
        {
            changes.Add((nameof(TrackNumber), TrackNumber?.ToString(), trackNumber.Value.ToString()));
            TrackNumber = trackNumber;
        }

        if (discNumber is > 0 && discNumber != DiscNumber)
        {
            changes.Add((nameof(DiscNumber), DiscNumber?.ToString(), discNumber.Value.ToString()));
            DiscNumber = discNumber;
        }

        return changes;
    }

    /// <summary>
    /// Persists a reconciler-elected <see cref="Library.AlbumIdentity"/> to this row so all tracks
    /// of one logical album carry the same album-level fields — and therefore resolve to the same
    /// destination folder and the same release id on disk (what keeps Navidrome from splitting the
    /// album). Album-level fields only: track-level fields (title, track/disc number, recording id,
    /// ISRC, artists) are never touched — the same guarantee <see cref="Library.AlbumIdentity"/>
    /// encodes at compile time. Only sets a field when the elected value is present and differs, so
    /// it never clears a member's value and repeated application converges to zero changes.
    /// Reversible — captures originals first. Deliberately does NOT touch
    /// <see cref="EnrichmentStatus"/>, <see cref="EnrichedAtUtc"/>, <see cref="MatchConfidence"/>
    /// or any grade, so it never triggers re-enrichment or an auto-regrade (grade staleness stays
    /// opt-in). Returns the field-level changes (empty when nothing changed) for the change log.
    /// </summary>
    /// <summary>
    /// The heal: <see cref="ApplyIdentityCorrection"/>, and when it changed anything, the album is marked
    /// as the healer's (<see cref="AlbumIdentityHealedAtUtc"/>).
    /// </summary>
    public IReadOnlyList<(string Field, string? OldValue, string? NewValue)> HealAlbumIdentity(
        Library.AlbumIdentity identity, DateTime nowUtc)
    {
        var changes = ApplyIdentityCorrection(identity);
        if (changes.Count > 0)
            AlbumIdentityHealedAtUtc = nowUtc;
        return changes;
    }

    public IReadOnlyList<(string Field, string? OldValue, string? NewValue)> ApplyIdentityCorrection(
        Library.AlbumIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        var changes = new List<(string, string?, string?)>();
        CaptureOriginalMetadata();

        if (!string.IsNullOrWhiteSpace(identity.Album) && !string.Equals(identity.Album, Album, StringComparison.Ordinal))
        {
            changes.Add((nameof(Album), Album, identity.Album));
            Album = identity.Album;
        }

        if (!string.IsNullOrWhiteSpace(identity.AlbumArtist) && !string.Equals(identity.AlbumArtist, AlbumArtist, StringComparison.Ordinal))
        {
            changes.Add((nameof(AlbumArtist), AlbumArtist, identity.AlbumArtist));
            AlbumArtist = identity.AlbumArtist;
        }

        if (identity.Year is > 0 && identity.Year != Year)
        {
            changes.Add((nameof(Year), Year?.ToString(), identity.Year.Value.ToString()));
            Year = identity.Year;
        }

        // Compilation is additive in the election (any member true wins), so only ever flip false→true.
        if (identity.IsCompilation && !IsCompilation)
        {
            changes.Add((nameof(IsCompilation), IsCompilation.ToString(), identity.IsCompilation.ToString()));
            IsCompilation = true;
        }

        if (identity.TotalDiscs is > 0 && identity.TotalDiscs != TotalDiscs)
        {
            changes.Add((nameof(TotalDiscs), TotalDiscs?.ToString(), identity.TotalDiscs.Value.ToString()));
            TotalDiscs = identity.TotalDiscs;
        }

        if (!string.IsNullOrWhiteSpace(identity.ReleaseTypePrimary) && !string.Equals(identity.ReleaseTypePrimary, ReleaseTypePrimary, StringComparison.Ordinal))
        {
            changes.Add((nameof(ReleaseTypePrimary), ReleaseTypePrimary, identity.ReleaseTypePrimary));
            ReleaseTypePrimary = identity.ReleaseTypePrimary;
        }

        if (!string.IsNullOrWhiteSpace(identity.ReleaseTypes) && !string.Equals(identity.ReleaseTypes, ReleaseTypes, StringComparison.Ordinal))
        {
            changes.Add((nameof(ReleaseTypes), ReleaseTypes, identity.ReleaseTypes));
            ReleaseTypes = identity.ReleaseTypes;
        }

        if (!string.IsNullOrWhiteSpace(identity.MusicBrainzReleaseId) && !string.Equals(identity.MusicBrainzReleaseId, MusicBrainzReleaseId, StringComparison.Ordinal))
        {
            changes.Add((nameof(MusicBrainzReleaseId), MusicBrainzReleaseId, identity.MusicBrainzReleaseId));
            MusicBrainzReleaseId = identity.MusicBrainzReleaseId;
        }

        if (!string.IsNullOrWhiteSpace(identity.MusicBrainzReleaseGroupId) && !string.Equals(identity.MusicBrainzReleaseGroupId, MusicBrainzReleaseGroupId, StringComparison.Ordinal))
        {
            changes.Add((nameof(MusicBrainzReleaseGroupId), MusicBrainzReleaseGroupId, identity.MusicBrainzReleaseGroupId));
            MusicBrainzReleaseGroupId = identity.MusicBrainzReleaseGroupId;
        }

        if (!string.IsNullOrWhiteSpace(identity.AlbumArtistMusicBrainzId) && !string.Equals(identity.AlbumArtistMusicBrainzId, AlbumArtistMusicBrainzId, StringComparison.Ordinal))
        {
            changes.Add((nameof(AlbumArtistMusicBrainzId), AlbumArtistMusicBrainzId, identity.AlbumArtistMusicBrainzId));
            AlbumArtistMusicBrainzId = identity.AlbumArtistMusicBrainzId;
        }

        return changes;
    }

    /// <summary>
    /// Pure read-only check matching <see cref="ApplyIdentityCorrection"/>'s exact change predicates,
    /// without mutating the entity or allocating change lists (used by dry-run detection and counting).
    /// </summary>
    public bool NeedsIdentityCorrection(Library.AlbumIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        return (!string.IsNullOrWhiteSpace(identity.Album) && !string.Equals(identity.Album, Album, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(identity.AlbumArtist) && !string.Equals(identity.AlbumArtist, AlbumArtist, StringComparison.Ordinal))
            || (identity.Year is > 0 && identity.Year != Year)
            || (identity.IsCompilation && !IsCompilation)
            || (identity.TotalDiscs is > 0 && identity.TotalDiscs != TotalDiscs)
            || (!string.IsNullOrWhiteSpace(identity.ReleaseTypePrimary) && !string.Equals(identity.ReleaseTypePrimary, ReleaseTypePrimary, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(identity.ReleaseTypes) && !string.Equals(identity.ReleaseTypes, ReleaseTypes, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(identity.MusicBrainzReleaseId) && !string.Equals(identity.MusicBrainzReleaseId, MusicBrainzReleaseId, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(identity.MusicBrainzReleaseGroupId) && !string.Equals(identity.MusicBrainzReleaseGroupId, MusicBrainzReleaseGroupId, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(identity.AlbumArtistMusicBrainzId) && !string.Equals(identity.AlbumArtistMusicBrainzId, AlbumArtistMusicBrainzId, StringComparison.Ordinal));
    }

    public void ApplyEnrichmentMatch(EnrichmentMatchData match)
    {
        CaptureOriginalMetadata();

        Artist = string.IsNullOrWhiteSpace(match.Artist) ? Artist : match.Artist;
        AlbumArtist = string.IsNullOrWhiteSpace(match.AlbumArtist) ? AlbumArtist : match.AlbumArtist;
        Title = string.IsNullOrWhiteSpace(match.Title) ? Title : match.Title;
        Album = string.IsNullOrWhiteSpace(match.Album) ? Album : match.Album;
        if (match.Year is not null) Year = match.Year;
        if (match.TrackNumber is not null) TrackNumber = match.TrackNumber;
        Artists = string.IsNullOrWhiteSpace(match.Artists) ? Artists : match.Artists;
        if (match.DiscNumber is not null) DiscNumber = match.DiscNumber;
        if (match.TotalDiscs is not null) TotalDiscs = match.TotalDiscs;
        if (match.TotalTracks is not null) TotalTracks = match.TotalTracks;
        if (match.IsCompilation is not null) IsCompilation = match.IsCompilation.Value;
        if (!string.IsNullOrWhiteSpace(match.ReleaseTypePrimary)) ReleaseTypePrimary = match.ReleaseTypePrimary;
        if (!string.IsNullOrWhiteSpace(match.ReleaseTypes)) ReleaseTypes = match.ReleaseTypes;
        if (!string.IsNullOrWhiteSpace(match.Genre)) Genre = match.Genre;
        if (!string.IsNullOrWhiteSpace(match.ReleaseDate)) ReleaseDate = match.ReleaseDate;
        if (!string.IsNullOrWhiteSpace(match.OriginalReleaseDate)) OriginalReleaseDate = match.OriginalReleaseDate;
        if (!string.IsNullOrWhiteSpace(match.Label)) Label = match.Label;
        if (!string.IsNullOrWhiteSpace(match.CatalogNumber)) CatalogNumber = match.CatalogNumber;
        if (!string.IsNullOrWhiteSpace(match.Upc)) Upc = match.Upc;
        if (!string.IsNullOrWhiteSpace(match.Composer)) Composer = match.Composer;
        if (!string.IsNullOrWhiteSpace(match.Copyright)) Copyright = match.Copyright;
        if (!string.IsNullOrWhiteSpace(match.ArtistSort)) ArtistSort = match.ArtistSort;
        if (!string.IsNullOrWhiteSpace(match.AlbumArtistSort)) AlbumArtistSort = match.AlbumArtistSort;
        MusicBrainzId = match.MusicBrainzId ?? MusicBrainzId;
        MusicBrainzReleaseId = match.MusicBrainzReleaseId ?? MusicBrainzReleaseId;
        MusicBrainzReleaseGroupId = match.MusicBrainzReleaseGroupId ?? MusicBrainzReleaseGroupId;
        AlbumArtistMusicBrainzId = match.AlbumArtistMusicBrainzId ?? AlbumArtistMusicBrainzId;
        ArtistMusicBrainzIds = string.IsNullOrWhiteSpace(match.ArtistMusicBrainzIds) ? ArtistMusicBrainzIds : match.ArtistMusicBrainzIds;
        SpotifyId = match.SpotifyId ?? SpotifyId;
        AcoustIdTrackId = match.AcoustIdTrackId ?? AcoustIdTrackId;
        if (!string.IsNullOrWhiteSpace(match.Isrc)) Isrc = match.Isrc;
        MatchedBy = match.MatchedBy;
        MatchConfidence = match.AdjustedScore;
        MatchWarnings = match.WarningsJson;
        EnrichmentStatus = match.RecommendedStatus;
        EnrichedAtUtc = DateTime.UtcNow;
        EnrichmentError = null;
    }

    // Records a provider's sub-threshold/needs-review hit on the row's review-bookkeeping
    // fields without overwriting Artist/Title/Album/IDs. Only "promotes" the row's
    // MatchedBy/MatchConfidence when the new confidence beats the previously-recorded one,
    // so the row tracks the best available candidate for review and bulk-approve.
    public void MarkProviderNeedsReview(string matchedBy, double confidence, string? warningsJson)
    {
        EnrichmentStatus = EnrichmentStatus.NeedsReview;
        EnrichedAtUtc = DateTime.UtcNow;
        EnrichmentError = null;

        if (MatchConfidence is null || confidence > MatchConfidence.Value)
        {
            MatchedBy = matchedBy;
            MatchConfidence = confidence;
            MatchWarnings = warningsJson;
        }
    }

    public void MarkEnrichmentFailed(string error)
    {
        var now = DateTime.UtcNow;
        EnrichmentStatus = EnrichmentStatus.Failed;
        EnrichmentError = Truncate(error, MaxErrorLength);
        EnrichmentLastAttemptedAtUtc = now;
        EnrichedAtUtc = now;
    }

    /// <summary>Locks the song's match so the pipeline won't touch it and resets can't undo it.</summary>
    public void LockManualApproval()
    {
        IsManuallyApproved = true;
        ManuallyApprovedAtUtc = DateTime.UtcNow;
    }

    /// <summary>Clears the manual-approval lock, allowing the pipeline to re-enrich it.</summary>
    public void UnlockManualApproval()
    {
        IsManuallyApproved = false;
        ManuallyApprovedAtUtc = null;
    }

    /// <summary>
    /// Puts the song back to <see cref="EnrichmentStatus.Pending"/> and drops every enrichment-derived
    /// value, including the <see cref="ProviderAttempts"/> that decide which providers re-run.
    /// <para>
    /// <b>Callers must load the song with <c>.Include(s =&gt; s.ProviderAttempts)</c>.</b> On an unloaded
    /// navigation the <c>Clear()</c> below is a silent no-op: the attempt rows survive, the orchestrator
    /// skips every provider that already has a Matched attempt (and every NoMatch/Failed one still on
    /// cooldown), and the song can sit in Pending — invisible in the destination library — until its
    /// cooldowns elapse.
    /// </para>
    /// <para>
    /// Resetting only makes the song <i>eligible</i> for enrichment; it does not queue it. Callers
    /// outside the sweeps must also enqueue it on <see cref="Enrichment.EnrichmentPipelineChannel"/>.
    /// </para>
    /// </summary>
    public void ResetEnrichment(bool restoreOriginal = true, bool force = false)
    {
        // Honor a manual-approval lock unless explicitly forced (e.g. an "unlock & reset" action).
        if (IsManuallyApproved && !force)
            return;

        if (force)
            UnlockManualApproval();

        if (restoreOriginal)
            RestoreOriginalMetadata();

        EnrichmentStatus = EnrichmentStatus.Pending;
        AlbumIdentityHealedAtUtc = null;
        MatchedBy = null;
        MatchConfidence = null;
        MatchWarnings = null;
        EnrichedAtUtc = null;
        EnrichmentLastAttemptedAtUtc = null;
        EnrichmentError = null;
        AcoustIdTrackId = null;
        MusicBrainzReleaseId = null;
        MusicBrainzReleaseGroupId = null;
        AlbumArtistMusicBrainzId = null;
        ArtistMusicBrainzIds = null;

        // Descriptive metadata is enrichment-sourced (no captured original to restore), so clear it.
        Genre = null;
        ReleaseDate = null;
        OriginalReleaseDate = null;
        Label = null;
        CatalogNumber = null;
        Upc = null;
        Composer = null;
        Copyright = null;
        ArtistSort = null;
        AlbumArtistSort = null;

        ProviderAttempts.Clear();

        ResetLyrics();
    }

    /// <summary>
    /// Derives the summary <see cref="EnrichmentStatus"/> from the set of
    /// <see cref="ProviderAttempts"/> for this song and the list of enabled providers.
    /// Delegates to <see cref="Enrichment.ConsensusEvaluator"/> so a single (unreliable)
    /// AcoustID hit can no longer mark a song Matched on its own — corroboration is required.
    /// </summary>
    public EnrichmentStatus ComputeSummaryStatus(IReadOnlySet<EnrichmentProvider> enabledProviders)
        => Enrichment.ConsensusEvaluator
            .Evaluate(this, enabledProviders, Enrichment.ConsensusEvaluator.DefaultIdentityOptions)
            .Status;

    // --- Duplicate detection lifecycle ---

    public void MarkAsDuplicate(int duplicateOfId, DuplicateFlagOwner flaggedBy)
    {
        IsDuplicate = true;
        DuplicateOfId = duplicateOfId;
        DuplicateFlaggedBy = flaggedBy;
    }

    public void ClearDuplicate()
    {
        IsDuplicate = false;
        DuplicateOfId = null;
        DuplicateFlaggedBy = DuplicateFlagOwner.Detection;
    }

    // --- Library build lifecycle ---

    public void MarkCopied()
    {
        LibraryBuildStatus = LibraryBuildStatus.Copied;
        LibraryBuildError = null;
    }

    public void MarkTagged()
    {
        LibraryBuildStatus = LibraryBuildStatus.Tagged;
    }

    public void MarkBuildDone(string destinationPath)
    {
        LibraryBuildStatus = LibraryBuildStatus.Done;
        // "Added to library" time — set once, on the FIRST successful build. A later in-place re-tag
        // (RequeueForRetag, which keeps this timestamp) must NOT bump it: album-identity heals and other
        // re-tags would otherwise resurface an old album at the top of every "recently added" view. A
        // genuine re-add (ResetLibraryBuild clears it) sets a fresh time here.
        LibraryBuiltAtUtc ??= DateTime.UtcNow;
        LibraryBuildError = null;
        LibraryBuildAttempts = 0;
        DestinationPath = destinationPath;
        PreviousDestinationPath = null;
    }

    /// <summary>
    /// A duplicate row gives its library file up to the row that was just built over the same path.
    /// The file is now the other row's bytes, so this row must not keep claiming it: two rows holding
    /// one path is what made the staged-source release re-check (and skip) the duplicate every sweep,
    /// and what would let a later delete or rebuild of the duplicate remove the keeper's file. Back to
    /// Pending with no path and no <see cref="PreviousDestinationPath"/> (that would make a rebuild
    /// delete the keeper's file as "its old copy"); duplicates are never build candidates, so it rests
    /// there until un-retired, and then builds fresh through the path guards.
    /// </summary>
    public void YieldDestinationPath()
    {
        LibraryBuildStatus = LibraryBuildStatus.Pending;
        DestinationPath = null;
        PreviousDestinationPath = null;
    }

    /// <summary>
    /// Hosted storage: the song joins the library as the file it already has, with no copy and no tags
    /// written. <see cref="DestinationPath"/> is left as it was, so a copy an earlier folder-mode build
    /// made is neither deleted nor read.
    /// </summary>
    public void MarkBuiltInPlace()
    {
        LibraryBuildStatus = LibraryBuildStatus.Done;
        LibraryBuiltAtUtc ??= DateTime.UtcNow;
        LibraryBuildError = null;
        LibraryBuildAttempts = 0;
        PreviousDestinationPath = null;
    }

    /// <summary>
    /// In the library: built, and holding a file to play there. A folder-mode build has a tagged
    /// destination copy; a hosted build has an asset instead. Queries spell the same rule in SQL.
    /// </summary>
    public bool IsBuilt =>
        LibraryBuildStatus == LibraryBuildStatus.Done && (DestinationPath != null || AudioAssetId != null);

    public void MarkBuildFailed(string error)
    {
        LibraryBuildStatus = LibraryBuildStatus.Failed;
        LibraryBuildError = Truncate(error, MaxErrorLength);
        // LibraryBuiltAtUtc is left alone: it is the first-build ("added to library") time, which a
        // failed attempt does not undo. A track that never built still has none, and a failed re-tag
        // must keep the old one, or MarkBuildDone's ??= stamps the retry as a fresh addition (#332).
        // Only ResetLibraryBuild (a genuine re-add) clears it.
        LibraryBuildLastAttemptedAtUtc = DateTime.UtcNow;
        LibraryBuildAttempts++;
    }

    public void ResetLibraryBuild()
    {
        LibraryBuildStatus = LibraryBuildStatus.Pending;
        LibraryBuiltAtUtc = null;
        LibraryBuildLastAttemptedAtUtc = null;
        LibraryBuildAttempts = 0;
        LibraryBuildError = null;
        // A released row reset twice before it is rebuilt keeps the pointer to its only file.
        if (DestinationPath is not null || !IsSourceReleased)
            PreviousDestinationPath = DestinationPath;
        DestinationPath = null;
    }

    /// <summary>
    /// Re-queues an already-built track so the next build re-copies and re-tags its destination file
    /// in place — WITHOUT touching enrichment. Keeps <see cref="DestinationPath"/> and points
    /// <see cref="PreviousDestinationPath"/> at it: that's the signal the builder's skip-copy fast path
    /// uses to force a real re-copy + re-tag instead of treating a same-size destination as "already
    /// built". Crucial because re-tagging a FLAC leaves its size identical (padding block), so without
    /// this the rewrite would be silently skipped. The previous == current path means no folder
    /// move/prune is triggered. Used to apply new tag-writing logic to files that already built.
    /// </summary>
    public void RequeueForRetag()
    {
        LibraryBuildStatus = LibraryBuildStatus.Pending;
        // Deliberately preserve LibraryBuiltAtUtc: a re-tag is the SAME track being rewritten in place,
        // not a new addition, so it keeps its original "added to library" time (MarkBuildDone won't
        // overwrite a non-null value). Only a real re-add via ResetLibraryBuild clears it.
        LibraryBuildLastAttemptedAtUtc = null;
        LibraryBuildAttempts = 0;
        LibraryBuildError = null;
        PreviousDestinationPath = DestinationPath;
    }

    /// <summary>
    /// <see cref="RequeueForRetag"/> for a built song whose lyrics changed, so its file carries the new
    /// ones. Does nothing in <see cref="StorageMode.Hosted"/>: no file carries lyrics there, and the
    /// requeue would only take the song out of the library until the next build.
    /// </summary>
    /// <returns>Whether a re-tag was queued.</returns>
    public bool RequeueForLyricsRetag(StorageMode storageMode)
    {
        if (storageMode == StorageMode.Hosted || LibraryBuildStatus != LibraryBuildStatus.Done)
            return false;

        RequeueForRetag();
        return true;
    }

    /// <summary>
    /// Points this row at a different (better-quality) source file while preserving everything the
    /// row *means*: Id (streaming URLs are Id-addressed), enrichment identity/tags, lyrics, and the
    /// Original* snapshot all survive; only the file-identity facts and the fingerprint change. Used
    /// by the Soulseek quality-upgrade merge and the sync-receive replace path. The caller must
    /// follow with <see cref="ResetLibraryBuild"/> so the builder swaps the destination file (an
    /// extension change relocates <see cref="DestinationPath"/>; the old file is pruned via
    /// <see cref="PreviousDestinationPath"/>), and owns resolving the <c>(OwnerUserId, SourcePath)</c>
    /// unique-index handoff when another row occupied the new path. <see cref="HasCoverArt"/> is
    /// deliberately untouched — it's refreshed by the next scan / cover pipeline, and
    /// <see cref="AcquiredAtUtc"/> is pinned on the way in so the swap never moves the track in
    /// "recently added".
    /// </summary>
    public void ApplySourceUpgrade(
        string sourcePath,
        long fileSizeBytes,
        string fileName,
        string extension,
        DateTime lastModifiedUtc,
        int? bitrate,
        string? fingerprint,
        int? durationSeconds,
        int? durationMs)
    {
        // Pin the acquisition date before the upgrade destroys the evidence for it. This method
        // overwrites IndexedAtUtc and every caller then clears LibraryBuiltAtUtc — exactly the two
        // stamps the client falls back to while AcquiredAtUtc is null. Without this, a row old
        // enough to predate the column reads as "added today" the moment it is upgraded, which is
        // the failure mode AcquiredAtUtc exists to prevent.
        AcquiredAtUtc ??= SeedAcquiredAt(LastModifiedUtc, IndexedAtUtc);
        SourcePath = sourcePath;
        FileSizeBytes = fileSizeBytes;
        FileName = fileName;
        Extension = extension;
        LastModifiedUtc = lastModifiedUtc;
        Bitrate = bitrate;
        Fingerprint = fingerprint;
        DurationSeconds = durationSeconds ?? DurationSeconds;
        DurationMs = durationMs ?? DurationMs;
        IndexedAtUtc = DateTime.UtcNow;
        // A new staged file exists at the new path, so the row is no longer source-less.
        SourceReleasedAtUtc = null;
        // Different bytes: the old asset stays for whoever else plays it, and this row is linked again
        // by the next hosted build or adoption pass.
        AudioAssetId = null;
        AudioAsset = null;
        // The old file's write snapshot no longer describes the new source; drop it so the next
        // build diffs from scratch instead of a stale baseline.
        LastWrittenTagsJson = null;
        LastWrittenAtUtc = null;
    }

    public void ResetPostFingerprint()
    {
        ResetEnrichment(restoreOriginal: true);
        ResetLibraryBuild();
        // A released row has no source to rebuild from — its previous destination is the only copy,
        // so it must survive the reset for the builder to re-copy from it.
        if (!IsSourceReleased)
            PreviousDestinationPath = null;
        ClearDuplicate();
        DuplicateKeeperPinnedAtUtc = null;
        IsUnreleased = false;
        // A re-fingerprint invalidates everything we knew about prior writes; drop the snapshot so the
        // next build diffs from the source-original baseline rather than a stale written state.
        LastWrittenTagsJson = null;
        LastWrittenAtUtc = null;
    }

    // --- Lyrics lifecycle ---

    public bool IsReadyForLyricsFetch =>
        !IsDeleted
        && (EnrichmentStatus == EnrichmentStatus.Matched || EnrichmentStatus == EnrichmentStatus.NeedsReview)
        && LyricsStatus == LyricsStatus.NotFetched
        && !string.IsNullOrWhiteSpace(Title)
        && !string.IsNullOrWhiteSpace(Artist);

    private static string? WithinLyricsLimit(string? text) =>
        text is null || text.Length > MaxLyricsCharacters || string.IsNullOrWhiteSpace(text) ? null : text;

    public void ApplyLyricsResult(
        string? syncedLyrics, string? plainLyrics, bool instrumental, int? lrclibId = null, double? lrclibDuration = null,
        LyricsOrigin origin = LyricsOrigin.Lrclib, int? geniusSongId = null)
    {
        IsInstrumental = instrumental;
        LyricsOrigin = origin;
        GeniusSongId = origin == LyricsOrigin.Genius ? geniusSongId : null;
        if (lrclibId is not null) LrclibId = lrclibId.Value.ToString();
        LrclibDurationSeconds = lrclibDuration is > 0 ? lrclibDuration : null;
        // New text means any earlier timing verdict (and any offset we applied to the old text) is void.
        ResetLyricsSyncCheck();
        if (instrumental)
        {
            LyricsStatus = LyricsStatus.Instrumental;
            SyncedLyrics = null;
            PlainLyrics = null;
            // LRCLIB's verdict is final, so a transcript made before it is neither shown nor tagged. It is
            // kept: the verdict can come from a search hit for another version, and a reset brings it back.
            PreferredLyricsSource = PreferredLyricsSource.Lrclib;
            return;
        }

        SetOfficialLyricsText(syncedLyrics, plainLyrics);

        if (SyncedLyrics is null && PlainLyrics is null)
        {
            LyricsStatus = LyricsStatus.NotFound;
        }
        else
        {
            LyricsStatus = LyricsStatus.Fetched;
        }
    }

    /// <summary>
    /// Stores the official lyric text, recording when the words changed. Every writer of the official text goes
    /// through here, so a change is never missed by the AI sync pass, which re-times the song when it sees one.
    /// </summary>
    public void SetOfficialLyricsText(string? syncedLyrics, string? plainLyrics)
    {
        var previousPlain = PlainLyrics;
        var previousSynced = SyncedLyrics;
        SyncedLyrics = WithinLyricsLimit(syncedLyrics);
        PlainLyrics = WithinLyricsLimit(plainLyrics);
        // A timing verdict, and any offset applied, was about the old LRC.
        if (SyncedLyrics != previousSynced)
            ResetLyricsSyncCheck();

        var changed = (PlainLyrics is not null && PlainLyrics != previousPlain)
            || (SyncedLyrics is not null && SyncedLyrics != previousSynced);
        if (!changed)
            return;

        // A new LRC counts as much as new words: a transcription aligned before it must not be shown over it.
        LyricsTextChangedAtUtc = DateTime.UtcNow;

        // An AI version shown because it was the official words re-timed is a timing of the old text now. The
        // new text is shown instead until it is re-timed (or, for a new LRC, for good).
        if (PreferredLyricsSource == PreferredLyricsSource.Transcribed && TranscriptionAlignedToReference)
            PreferredLyricsSource = PreferredLyricsSource.Lrclib;
    }

    public void MarkLyricsNotFound()
    {
        LyricsStatus = LyricsStatus.NotFound;
        SyncedLyrics = null;
        PlainLyrics = null;
        LyricsOrigin = LyricsOrigin.Lrclib;
        GeniusSongId = null;
    }

    public void MarkLyricsFailed()
    {
        LyricsStatus = LyricsStatus.Failed;
    }

    // --- Lyrics re-check (LRCLIB grows over time) ---

    /// <summary>
    /// True when a *later* LRCLIB query could still improve this song's lyrics: it 404'd, the fetch
    /// errored, or it returned unsynced lyrics only and an LRC may have been contributed since.
    /// Songs confirmed instrumental, songs that already have synced lyrics, and songs still at
    /// <see cref="LyricsStatus.NotFetched"/> (owned by the backfill sweep, which fetches immediately
    /// rather than after a cooldown) are deliberately excluded.
    /// </summary>
    public bool IsLyricsRecheckCandidate =>
        !IsDeleted
        && (EnrichmentStatus == EnrichmentStatus.Matched || EnrichmentStatus == EnrichmentStatus.NeedsReview)
        && !string.IsNullOrWhiteSpace(Title)
        && !string.IsNullOrWhiteSpace(Artist)
        && (LyricsStatus == LyricsStatus.NotFound
            || LyricsStatus == LyricsStatus.Failed
            || (LyricsStatus == LyricsStatus.Fetched && string.IsNullOrWhiteSpace(SyncedLyrics)));

    /// <summary>
    /// Records a completed LRCLIB attempt and schedules the next one. The delay doubles per attempt
    /// (<see cref="ComputeLyricsRecheckDelayDays"/>) so a track LRCLIB genuinely doesn't carry is asked
    /// about ever more rarely instead of forever on a fixed interval — LRCLIB is a free community
    /// service. Clears the schedule outright once the outcome is terminal (synced lyrics or
    /// instrumental), so a resolved song never queues again.
    /// </summary>
    public void RecordLyricsAttempt(DateTime nowUtc, int baseCooldownDays, int maxCooldownDays)
    {
        LyricsLastAttemptedAtUtc = nowUtc;
        LyricsFetchAttempts++;
        LyricsNextRecheckAfterUtc = IsLyricsRecheckCandidate
            ? nowUtc.AddDays(ComputeLyricsRecheckDelayDays(LyricsFetchAttempts, baseCooldownDays, maxCooldownDays))
            : null;
    }

    /// <summary>
    /// Exponential backoff for lyrics re-checks: <c>base * 2^(attempts-1)</c>, capped at <paramref name="maxCooldownDays"/>.
    /// The shift is bounded before it is applied so a long-lived song can't overflow the exponent.
    /// </summary>
    public static int ComputeLyricsRecheckDelayDays(int attempts, int baseCooldownDays, int maxCooldownDays)
    {
        if (maxCooldownDays < baseCooldownDays)
            maxCooldownDays = baseCooldownDays;

        var exponent = Math.Clamp(attempts - 1, 0, 20);
        var delay = (long)baseCooldownDays << exponent;
        return (int)Math.Min(delay, maxCooldownDays);
    }

    /// <summary>
    /// Applies an LRCLIB re-check result, but only when it is strictly better than what is already
    /// stored — returning true when it was applied. A re-check must never *lose* lyrics: LRCLIB search
    /// results shift over time, so a later query returning nothing (or a bare instrumental flag) for a
    /// song we already have plain lyrics for is treated as noise and ignored rather than clearing them.
    /// Anything that would leave the song unchanged returns false so the caller skips the re-tag.
    /// Plain text follows a strict one-way upgrade order: Genius → Apple Music → LRCLIB.
    /// </summary>
    public bool TryApplyLyricsUpgrade(
        string? syncedLyrics, string? plainLyrics, bool instrumental, int? lrclibId = null, double? lrclibDuration = null,
        LyricsOrigin origin = LyricsOrigin.Lrclib, int? geniusSongId = null)
    {
        // Oversized fields cannot count as an upgrade and displace stored lyrics.
        syncedLyrics = WithinLyricsLimit(syncedLyrics);
        plainLyrics = WithinLyricsLimit(plainLyrics);

        // Already the best outcome LRCLIB can give us — nothing to upgrade.
        if (!string.IsNullOrWhiteSpace(SyncedLyrics))
            return false;

        var hasPlain = !string.IsNullOrWhiteSpace(PlainLyrics);

        if (instrumental)
        {
            // Only trust an instrumental verdict when we're not holding real lyrics for the track.
            if (hasPlain)
                return false;

            ApplyLyricsResult(null, null, true, lrclibId, lrclibDuration, origin, geniusSongId);
            return true;
        }

        var gainedSynced = !string.IsNullOrWhiteSpace(syncedLyrics);
        // Plain text upgrades one-way along the source order: Genius → Apple Music → LRCLIB.
        var gainedPlain = (!hasPlain
                || (LyricsOrigin == LyricsOrigin.Genius && origin is LyricsOrigin.Lrclib or LyricsOrigin.AppleMusic)
                || (LyricsOrigin == LyricsOrigin.AppleMusic && origin == LyricsOrigin.Lrclib))
            && !string.IsNullOrWhiteSpace(plainLyrics);
        // The same LRCLIB entry with different words is a correction someone made there. A different entry is
        // not: search results shift over time, and taking each new one would swap the words back and forth.
        var corrected = hasPlain
            && origin == LyricsOrigin.Lrclib && LyricsOrigin == LyricsOrigin.Lrclib
            && lrclibId is not null && LrclibId == lrclibId.Value.ToString()
            && !string.IsNullOrWhiteSpace(plainLyrics) && plainLyrics != PlainLyrics;
        if (!gainedSynced && !gainedPlain && !corrected)
            return false;

        var plainFromSameSource = origin == LyricsOrigin ? PlainLyrics : null;
        ApplyLyricsResult(syncedLyrics, plainLyrics ?? plainFromSameSource, false, lrclibId, lrclibDuration, origin, geniusSongId);
        return true;
    }

    public void ResetLyrics()
    {
        LyricsStatus = LyricsStatus.NotFetched;
        SyncedLyrics = null;
        PlainLyrics = null;
        IsInstrumental = null;
        LrclibId = null;
        LyricsOrigin = LyricsOrigin.Lrclib;
        GeniusSongId = null;
        // Back to NotFetched means the backfill sweep fetches immediately, so the re-check backoff
        // starts from scratch rather than inheriting the old song's cooldown.
        LyricsLastAttemptedAtUtc = null;
        LyricsFetchAttempts = 0;
        LyricsNextRecheckAfterUtc = null;
        LyricsTextChangedAtUtc = null;
        LrclibDurationSeconds = null;
        ResetLyricsSyncCheck();
        // The pronunciation/translation was generated from these lyrics — resetting them makes it stale.
        ResetLyricsTranslation();
    }

    // --- AI transcription lifecycle ---

    /// <param name="alignedToReference">
    /// True when these lines are the song's official words re-timed against the audio rather than the AI's
    /// own guess at the words — the bit <see cref="LyricsProvenance"/> turns into an "AI enhanced" vs
    /// "AI generated" label.
    /// </param>
    /// <param name="lineTimingJson">The line timer's result for the official LRC, or null when it did not run.</param>
    public void ApplyTranscriptionResult(
        string? syncedLyrics, string? plainLyrics, string model, bool alignedToReference = false, string? lineTimingJson = null)
    {
        LyricsLineTimingJson = lineTimingJson;
        TranscribedSyncedLyrics = WithinLyricsLimit(syncedLyrics);
        TranscribedPlainLyrics = WithinLyricsLimit(plainLyrics);
        TranscriptionStatus = TranscriptionStatus.Completed;
        TranscribedAtUtc = DateTime.UtcNow;
        TranscriptionModel = model;
        TranscriptionError = null;
        TranscriptionAlignedToReference = alignedToReference;
        TranscriptionWordsStampUtc = LyricsTextChangedAtUtc;

        // Words heard now outweigh an earlier transcription that heard none. A song LRCLIB calls instrumental
        // keeps that verdict.
        if (IsInstrumental == true && LyricsStatus != LyricsStatus.Instrumental
            && (TranscribedSyncedLyrics is not null || TranscribedPlainLyrics is not null))
        {
            IsInstrumental = false;
        }
    }

    /// <summary>
    /// Records a transcription that heard no singing in a song nobody has published lyrics for, and marks the
    /// song instrumental on that evidence. <see cref="LyricsStatus"/> is left as it is, so the lyrics re-check
    /// keeps asking, and lyrics it finds later clear the mark (<see cref="ApplyLyricsResult"/>), as does a
    /// later transcription that hears words. That status is also how the apps tell this mark from LRCLIB's.
    /// </summary>
    public void ApplyHeardNoSinging(string model)
    {
        ApplyTranscriptionResult(null, null, model);
        IsInstrumental = true;
    }

    public void MarkTranscriptionFailed(string error)
    {
        TranscriptionStatus = TranscriptionStatus.Failed;
        TranscriptionError = Truncate(error, MaxErrorLength);
        TranscribedAtUtc = DateTime.UtcNow;
        TranscriptionWordsStampUtc = LyricsTextChangedAtUtc;
    }

    // --- Lyrics timing validation lifecycle ---

    /// <summary>Clears every timing verdict, including a measured offset. Call whenever the LRC text changes.</summary>
    public void ResetLyricsSyncCheck()
    {
        LyricsSyncStatus = LyricsSyncStatus.NotChecked;
        LyricsSyncIssue = null;
        LyricsSyncCheckedAtUtc = null;
        LyricsSyncOffsetMs = null;
        LyricsSyncShiftedAtUtc = null;
        LyricsSyncShiftProbeVersion = null;
        LyricsSyncConfidence = null;
        LyricsSyncProbeAttempts = 0;
    }

    /// <summary>Normalizes a timing verdict issue the same way <see cref="ApplyLyricsSyncVerdict"/> persists it.</summary>
    internal static string? NormalizeLyricsSyncIssue(LyricsSyncStatus status, string? issue) =>
        status is LyricsSyncStatus.Ok or LyricsSyncStatus.Corrected or LyricsSyncStatus.Plausible || issue is null
            ? null
            : Truncate(issue, MaxErrorLength);

    /// <summary>Records a verdict from the free (arithmetic) checks or from the AI probe.</summary>
    public void ApplyLyricsSyncVerdict(LyricsSyncStatus status, string? issue, double? confidence = null)
    {
        LyricsSyncStatus = status;
        LyricsSyncIssue = NormalizeLyricsSyncIssue(status, issue);
        LyricsSyncCheckedAtUtc = DateTime.UtcNow;
        if (confidence is not null)
            LyricsSyncConfidence = confidence;
    }

    /// <summary>
    /// Replaces <see cref="SyncedLyrics"/> with the same lines shifted by a measured constant offset. The
    /// words are untouched — only the timestamps move — so the result stays the human-written lyric with
    /// AI-derived timing, which <see cref="LyricsProvenance"/> reports as <see cref="LyricsProvenance.AiEnhanced"/>.
    /// <paramref name="probeVersion"/> is the <see cref="Enrichment.LyricsTimingProbe.ShiftVersion"/> that measured it.
    /// </summary>
    public void ApplyLyricsSyncOffset(string shiftedLrc, int offsetMs, double? confidence, int probeVersion)
    {
        SyncedLyrics = string.IsNullOrWhiteSpace(shiftedLrc) ? SyncedLyrics : shiftedLrc;
        // Accumulate: a second probe measures against the ALREADY-shifted text, so the total drift from the
        // LRCLIB original is the sum, and that total is what the label reasons about.
        var shiftedBefore = LyricsSyncOffsetMs is not null;
        LyricsSyncOffsetMs = (LyricsSyncOffsetMs ?? 0) + offsetMs;
        // The oldest probe in the sum, so an offset that holds an old probe's shift is never taken for a newer one's.
        // An earlier shift with no version predates the column, and stays unversioned.
        LyricsSyncShiftProbeVersion = !shiftedBefore ? probeVersion
            : LyricsSyncShiftProbeVersion is { } earlier ? Math.Min(earlier, probeVersion)
            : null;
        ApplyLyricsSyncVerdict(LyricsSyncStatus.Corrected, null, confidence);
        LyricsSyncShiftedAtUtc = LyricsSyncCheckedAtUtc;
    }

    /// <summary>
    /// Takes back <see cref="ApplyLyricsSyncOffset"/>: stores the LRC with its lines moved back and clears the
    /// verdict, so the probe checks the song again. Like the shift, it bypasses <see cref="SetOfficialLyricsText"/>,
    /// because the words did not change.
    /// </summary>
    public void RevertLyricsSyncOffset(string originalLrc)
    {
        if (string.IsNullOrWhiteSpace(originalLrc))
            throw new ArgumentException("An LRC to restore is required.", nameof(originalLrc));
        SyncedLyrics = originalLrc;
        ResetLyricsSyncCheck();
    }

    /// <summary>
    /// Whether the current timing verdict rests on audio: a probe has run on these lines, or they carry a shift
    /// one measured. A verdict reset by new lines is not heard, nor is an Ok from before
    /// <see cref="LyricsSyncStatus.Plausible"/> that no probe made.
    /// </summary>
    public bool LyricsSyncHeard => LyricsSyncStatus == LyricsSyncStatus.Corrected
        || (LyricsSyncStatus != LyricsSyncStatus.NotChecked && LyricsSyncProbeAttempts > 0);

    /// <summary>Notes that the paid AI probe ran, whatever it concluded, so a hopeless row stops being retried.</summary>
    public void RecordLyricsSyncProbeAttempt() => LyricsSyncProbeAttempts++;

    // --- AI pronunciation/translation lifecycle ---

    /// <summary>
    /// Stores the LLM-generated pronunciation + translation. All-null lyrics with an "en" language code
    /// is a valid Completed outcome: the song was already English, so there was nothing to generate.
    /// </summary>
    public void ApplyLyricsTranslationResult(
        string? romanizedSynced,
        string? romanizedPlain,
        string? translatedSynced,
        string? translatedPlain,
        string? languageCode,
        string model,
        string? sourceHash = null)
    {
        RomanizedSyncedLyrics = string.IsNullOrWhiteSpace(romanizedSynced) ? null : romanizedSynced;
        RomanizedPlainLyrics = string.IsNullOrWhiteSpace(romanizedPlain) ? null : romanizedPlain;
        TranslatedSyncedLyrics = string.IsNullOrWhiteSpace(translatedSynced) ? null : translatedSynced;
        TranslatedPlainLyrics = string.IsNullOrWhiteSpace(translatedPlain) ? null : translatedPlain;
        DetectedLyricsLanguage = string.IsNullOrWhiteSpace(languageCode) ? null : languageCode;
        LyricsTranslationStatus = LyricsTranslationStatus.Completed;
        LyricsTranslatedAtUtc = DateTime.UtcNow;
        LyricsTranslationModel = model;
        LyricsTranslationError = null;
        LyricsTranslationSourceHash = sourceHash;
    }

    public void MarkLyricsTranslationFailed(string error)
    {
        LyricsTranslationStatus = LyricsTranslationStatus.Failed;
        LyricsTranslationError = Truncate(error, MaxErrorLength);
        LyricsTranslatedAtUtc = DateTime.UtcNow;
    }

    public void ResetLyricsTranslation()
    {
        LyricsTranslationStatus = LyricsTranslationStatus.NotRequested;
        RomanizedSyncedLyrics = null;
        RomanizedPlainLyrics = null;
        TranslatedSyncedLyrics = null;
        TranslatedPlainLyrics = null;
        DetectedLyricsLanguage = null;
        LyricsTranslatedAtUtc = null;
        LyricsTranslationModel = null;
        LyricsTranslationError = null;
        LyricsTranslationSourceHash = null;
    }

    // --- Soft delete ---

    public void SoftDelete()
    {
        DeletedAtUtc = DateTime.UtcNow;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}

public enum EnrichmentStatus
{
    Pending = 0,
    Matched = 1,
    NeedsReview = 2,
    Failed = 3,
}

public enum LibraryBuildStatus
{
    Pending = 0,
    Copied = 1,
    Tagged = 2,
    Done = 3,
    Failed = 4,
}

public enum LyricsStatus
{
    NotFetched = 0,
    Fetched = 1,
    Instrumental = 2,
    NotFound = 3,
    Failed = 4,
}

public enum TranscriptionStatus
{
    NotRequested = 0,
    Pending = 1,
    Completed = 2,
    Failed = 3,
}

/// <summary>Where a song's stored lyrics were fetched from. DB contract — never renumber.</summary>
public enum LyricsOrigin
{
    Lrclib = 0,
    Genius = 1,
    AppleMusic = 2,
}

public enum PreferredLyricsSource
{
    Lrclib = 0,
    Transcribed = 1,
}

/// <summary>Outcome of checking a stored LRC's timestamps against the actual audio. DB contract — never renumber.</summary>
public enum LyricsSyncStatus
{
    /// <summary>No verdict yet (no synced lyrics, or the check has not run).</summary>
    NotChecked = 0,

    /// <summary>
    /// The AI probe heard the lines in place: the timing is confirmed against the audio. Only a probe gives it,
    /// and the sweep never checks an Ok again; the free checks' "nothing wrong" is <see cref="Plausible"/>.
    /// </summary>
    Ok = 1,

    /// <summary>The timing is inconsistent with the track — most often an LRC belonging to a different recording.</summary>
    Suspect = 2,

    /// <summary>The AI probe found a constant offset and shifted every line by it; the timing is now trusted.</summary>
    Corrected = 3,

    /// <summary>Checked, but nothing conclusive could be said (too few lines, unknown track duration).</summary>
    Unverifiable = 4,

    /// <summary>
    /// The free arithmetic checks found nothing wrong, and no probe has listened yet. Not a confirmation: an LRC
    /// running a few seconds early or late passes every free check, so the probe sweep still owes it a listen.
    /// </summary>
    Plausible = 5,
}

/// <summary>How much of the lyrics the app is currently displaying came from an AI. DB contract — never renumber.</summary>
public enum LyricsProvenance
{
    /// <summary>Human-contributed LRCLIB lyrics, timing untouched.</summary>
    Human = 0,

    /// <summary>The song's official words, re-timed by AI — a forced alignment or a measured constant offset.</summary>
    AiEnhanced = 1,

    /// <summary>Both the words and the timing came from an AI transcription of the audio.</summary>
    AiGenerated = 2,
}

public enum LyricsTranslationStatus
{
    NotRequested = 0,
    Pending = 1,
    Completed = 2,
    Failed = 3,
}
