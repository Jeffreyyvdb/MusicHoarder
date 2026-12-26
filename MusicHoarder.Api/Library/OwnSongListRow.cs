using System.Text.Json;
using System.Text.Json.Serialization;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>What a song's list row takes from outside the song's own columns.</summary>
internal readonly record struct OwnSongContext(
    bool ShowsHostDetails,
    SongOrigin Origin,
    DateTime? SpotifyAddedAtUtc,
    DateTime? SpotifyLikedAtUtc);

/// <summary>
/// One of the caller's own songs as <c>GET /songs</c> sends it. The properties are the row's keys, in
/// the order they are written; <c>SongsListContractTests</c> pins the set. See
/// <c>SongsEndpoints.ListSongs</c> for what may be added here.
/// </summary>
internal sealed class OwnSongListRow
{
    private byte[]? _rendered;

    private OwnSongListRow(OwnSongContext context) => Context = context;

    /// <summary>What this row was made with, beside the song's columns. Not part of the response.</summary>
    internal OwnSongContext Context { get; }

    /// <summary>The row as JSON, as <see cref="RenderedConverter"/> writes it.</summary>
    internal byte[] Rendered => _rendered ??= JsonSerializer.SerializeToUtf8Bytes(this, RenderedConverter.Plain);

    public required int Id { get; init; }
    public required string SourcePath { get; init; }
    public required string FileName { get; init; }
    public required string Extension { get; init; }
    public required long FileSizeBytes { get; init; }
    /// <summary>
    /// When the track entered the collection. A row from before that column existed (the migration
    /// backfilled it, so this is a safety net) takes the oldest of the two stamps it does carry, the
    /// same fallback AlbumProjection.AddedAt applies — decided here so the list need not carry
    /// IndexedAtUtc and LibraryBuiltAtUtc just for it.
    /// </summary>
    public required DateTime? AcquiredAtUtc { get; init; }
    public required DateTime? DeletedAtUtc { get; init; }
    public required string? Artist { get; init; }
    public required string? Artists { get; init; }
    public required string? AlbumArtist { get; init; }
    public required string? Album { get; init; }
    public required string? Title { get; init; }
    public required int? Year { get; init; }
    public required int? TrackNumber { get; init; }
    public required int? DurationSeconds { get; init; }
    public required int? DurationMs { get; init; }
    public required int? Bitrate { get; init; }
    public required double? ReplayGainTrackGain { get; init; }
    public required double? ReplayGainTrackPeak { get; init; }
    public required double? ReplayGainAlbumGain { get; init; }
    public required double? ReplayGainAlbumPeak { get; init; }
    public required bool HasCoverArt { get; init; }
    /// <summary>
    /// Content version for the cover URL: present only when the row says it has art, so artless rows
    /// don't pay for it. Lets the client cache <c>…/cover?v=…</c> immutably.
    /// </summary>
    public required string? CoverVersion { get; init; }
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
    public required EnrichmentStatus EnrichmentStatus { get; init; }
    public required string? MatchedBy { get; init; }
    public required double? MatchConfidence { get; init; }
    public required string[]? MatchWarnings { get; init; }
    /// <summary>
    /// Released vs unreleased (leak/snippet/stem), derived from the tracker category the enrichment
    /// match already recorded — see ReleaseClassifier.
    /// </summary>
    public required string ReleaseClassification { get; init; }
    public required bool OriginalMetadataCaptured { get; init; }
    public required bool IsDuplicate { get; init; }
    public required int? DuplicateOfId { get; init; }
    public required LibraryBuildStatus LibraryBuildStatus { get; init; }
    public required string? DestinationPath { get; init; }
    public required string LyricsStatus { get; init; }
    public required bool HasSyncedLyrics { get; init; }
    public required bool HasPlainLyrics { get; init; }
    public required bool? IsInstrumental { get; init; }
    public required bool HasTranscribedLyrics { get; init; }
    public required string PreferredLyricsSource { get; init; }
    /// <summary>
    /// How much AI is in the lyrics this row would display, plus what the timing check concluded —
    /// the badge in the player and the "timing looks off" affordance both read these.
    /// </summary>
    public required string LyricsProvenance { get; init; }
    public required string LyricsSyncStatus { get; init; }
    public required int? LyricsSyncOffsetMs { get; init; }
    public required DateTime? LikedAtUtc { get; init; }
    public required int? Rating { get; init; }
    public required int PlayCount { get; init; }
    public required DateTime? LastPlayedAtUtc { get; init; }
    /// <summary>How the file got here, and which collection asked for it.</summary>
    public required string OriginKind { get; init; }
    public required string OriginSource { get; init; }
    public required string? OriginDetail { get; init; }
    /// <summary>Spotify's own save date, distinct from LikedAtUtc, which is the local heart.</summary>
    public required DateTime? SpotifyAddedAtUtc { get; init; }
    /// <summary>
    /// Spotify's save date for the Liked Songs collection <i>specifically</i> — what the library's
    /// "Spotify Liked" filter tests and orders by. SpotifyAddedAtUtc cannot answer that: a playlist
    /// wishlist link also carries a date.
    /// </summary>
    public required DateTime? SpotifyLikedAtUtc { get; init; }
    public required bool HasMusicVideo { get; init; }
    /// <summary>
    /// Whether the owner asked for this track or album completion added it. Unlike the derived
    /// Origin* fields this is a stored column, so it's the one "My music" filters on. Kept as a
    /// string alongside IsAlbumFill: shipped Android builds read this name.
    /// </summary>
    public required string AcquisitionIntent { get; init; }
    /// <summary>
    /// This and <see cref="IsBuilt"/> are two facts both clients used to work out for themselves,
    /// from a stringly-typed enum and from a status-plus-path pair. They are decided here, so each has
    /// one definition instead of one per client. The clients keep their old derivations as a fallback,
    /// because a phone from the Play Store can be newer than the self-hosted server it talks to. Those
    /// can go once no supported server predates these fields.
    /// </summary>
    public required bool IsAlbumFill { get; init; }
    public required bool IsBuilt { get; init; }

    internal static OwnSongListRow From(OwnSongColumns s, OwnSongContext context)
    {
        var matchWarnings = Endpoints.SongsEndpoints.DeserializeWarnings(s.MatchWarnings);
        return new OwnSongListRow(context)
        {
            Id = s.Id,
            SourcePath = context.ShowsHostDetails ? s.SourcePath : "",
            FileName = s.FileName,
            Extension = s.Extension,
            FileSizeBytes = s.FileSizeBytes,
            AcquiredAtUtc = s.AcquiredAtUtc
                ?? (s.LibraryBuiltAtUtc is { } built && built < s.IndexedAtUtc ? built : s.IndexedAtUtc),
            DeletedAtUtc = s.DeletedAtUtc,
            Artist = s.Artist,
            Artists = s.Artists,
            AlbumArtist = s.AlbumArtist,
            Album = s.Album,
            Title = s.Title,
            Year = s.Year,
            TrackNumber = s.TrackNumber,
            DurationSeconds = s.DurationSeconds,
            DurationMs = s.DurationMs,
            Bitrate = s.Bitrate,
            ReplayGainTrackGain = s.ReplayGainTrackGain,
            ReplayGainTrackPeak = s.ReplayGainTrackPeak,
            ReplayGainAlbumGain = s.ReplayGainAlbumGain,
            ReplayGainAlbumPeak = s.ReplayGainAlbumPeak,
            HasCoverArt = s.HasCoverArt,
            CoverVersion = s.HasCoverArt
                ? CoverVersionStamp.ForSong(
                    s.Id, s.LastModifiedUtc, s.LibraryBuiltAtUtc, s.HasCoverArt,
                    s.DestinationPath, s.SourcePath, s.CoverUpdatedAtUtc)
                : null,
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
            EnrichmentStatus = s.EnrichmentStatus,
            MatchedBy = s.MatchedBy,
            MatchConfidence = s.MatchConfidence,
            MatchWarnings = matchWarnings,
            ReleaseClassification = ReleaseClassifier
                .Classify(s.IsUnreleased, s.EnrichmentStatus, s.MatchedBy, matchWarnings, s.Isrc, s.SpotifyId, s.EveryProviderFoundNothing)
                .ToString(),
            OriginalMetadataCaptured = s.OriginalMetadataCaptured,
            IsDuplicate = s.IsDuplicate,
            DuplicateOfId = s.DuplicateOfId,
            LibraryBuildStatus = s.LibraryBuildStatus,
            DestinationPath = context.ShowsHostDetails ? s.DestinationPath : null,
            LyricsStatus = s.LyricsStatus.ToString(),
            HasSyncedLyrics = s.HasSyncedLyrics,
            HasPlainLyrics = s.HasPlainLyrics,
            IsInstrumental = s.IsInstrumental,
            HasTranscribedLyrics = s.HasTranscribedLyrics,
            PreferredLyricsSource = s.PreferredLyricsSource.ToString(),
            LyricsProvenance = SongMetadata.ComputeLyricsProvenance(
                showingTranscription:
                    s.HasTranscribedLyrics
                    && s.LyricsStatus != Persistence.LyricsStatus.Instrumental
                    && (s.PreferredLyricsSource == Persistence.PreferredLyricsSource.Transcribed
                        || (s.SyncedLyricsBlank && s.PlainLyricsBlank)),
                alignedToReference: s.TranscriptionAlignedToReference,
                hasSyncedLyrics: !s.SyncedLyricsBlank,
                syncOffsetMs: s.LyricsSyncOffsetMs).ToString(),
            LyricsSyncStatus = s.LyricsSyncStatus.ToString(),
            LyricsSyncOffsetMs = s.LyricsSyncOffsetMs,
            LikedAtUtc = s.LikedAtUtc,
            Rating = s.Rating,
            PlayCount = s.PlayCount,
            LastPlayedAtUtc = s.LastPlayedAtUtc,
            OriginKind = context.Origin.Kind.ToString(),
            OriginSource = context.Origin.Source.ToString(),
            OriginDetail = context.Origin.Detail,
            SpotifyAddedAtUtc = context.SpotifyAddedAtUtc,
            SpotifyLikedAtUtc = context.SpotifyLikedAtUtc,
            HasMusicVideo = s.HasMusicVideo,
            AcquisitionIntent = s.AcquisitionIntent.ToString(),
            IsAlbumFill = s.AcquisitionIntent == SongAcquisitionIntent.AlbumFill,
            IsBuilt = s.IsBuilt,
        };
    }

    /// <summary>
    /// Writes a row as the JSON it was written as before. After one play that is every row but one,
    /// and rendering all of them again was a third of what the list cost.
    /// </summary>
    internal sealed class RenderedConverter : JsonConverter<OwnSongListRow>
    {
        // As SongsEndpoints.SongsListJson, minus this converter.
        internal static readonly JsonSerializerOptions Plain = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public override OwnSongListRow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("A list row is only ever written.");

        public override void Write(Utf8JsonWriter writer, OwnSongListRow value, JsonSerializerOptions options) =>
            writer.WriteRawValue(value.Rendered, skipInputValidation: true);
    }
}
