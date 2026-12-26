using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Library;

/// <summary>
/// The user-meaningful subset of tags MusicHoarder writes to a destination file, projected so a build
/// can be diffed against the previous write to produce <see cref="LibraryWriteEvent"/>s. It mirrors
/// <see cref="TagLibLibraryTagWriter.WriteTagsAsync"/>: album-IDENTITY fields come from the reconciled
/// <see cref="AlbumIdentity"/> (shared across the folder — this is where consolidation shows up),
/// track-level fields come from the <see cref="SongMetadata"/>, and the Various-Artists substitution is
/// applied for compilations. Lyrics are reduced to a presence flag so the feed reads "Lyrics added"
/// rather than dumping the whole LRC.
///
/// Each field value is normalized to a string (null/empty are equivalent for diffing). The static
/// <see cref="Fields"/> list is the single ordered source of truth for which fields the feed surfaces
/// and which are album-identity — a test asserts it matches what the writer touches, to catch drift.
/// </summary>
public sealed record WrittenTagSet(
    string? Title,
    string? Artist,
    string? Artists,
    string? ArtistMusicBrainzIds,
    string? AlbumArtist,
    string? Album,
    string? Year,
    string? TrackNumber,
    string? DiscNumber,
    string? TotalDiscs,
    string? Isrc,
    string? MusicBrainzRecordingId,
    string? MusicBrainzReleaseId,
    string? MusicBrainzReleaseGroupId,
    string? AlbumArtistMusicBrainzId,
    string? ReleaseTypes,
    string? IsCompilation,
    string? Genre,
    string? ReleaseDate,
    string? OriginalReleaseDate,
    string? Label,
    string? CatalogNumber,
    string? Upc,
    string? Composer,
    string? Copyright,
    string? ArtistSort,
    string? AlbumArtistSort,
    string? Lyrics)
{
    private const string VariousArtists = "Various Artists";

    /// <summary>Ordered field accessors with their album-identity classification — the diff iterates this.</summary>
    public static readonly IReadOnlyList<(string Name, bool IsAlbumIdentity, Func<WrittenTagSet, string?> Get)> Fields =
    [
        (nameof(Title), false, s => s.Title),
        (nameof(Artist), false, s => s.Artist),
        (nameof(Artists), false, s => s.Artists),
        (nameof(ArtistMusicBrainzIds), false, s => s.ArtistMusicBrainzIds),
        (nameof(AlbumArtist), true, s => s.AlbumArtist),
        (nameof(Album), true, s => s.Album),
        (nameof(Year), true, s => s.Year),
        (nameof(TrackNumber), false, s => s.TrackNumber),
        (nameof(DiscNumber), false, s => s.DiscNumber),
        (nameof(TotalDiscs), true, s => s.TotalDiscs),
        (nameof(Isrc), false, s => s.Isrc),
        (nameof(MusicBrainzRecordingId), false, s => s.MusicBrainzRecordingId),
        (nameof(MusicBrainzReleaseId), true, s => s.MusicBrainzReleaseId),
        (nameof(MusicBrainzReleaseGroupId), true, s => s.MusicBrainzReleaseGroupId),
        (nameof(AlbumArtistMusicBrainzId), true, s => s.AlbumArtistMusicBrainzId),
        (nameof(ReleaseTypes), true, s => s.ReleaseTypes),
        (nameof(IsCompilation), true, s => s.IsCompilation),
        // Descriptive fields written from the song row (not the reconciled identity), so classified
        // track-level for the feed even though several are album-level in nature.
        (nameof(Genre), false, s => s.Genre),
        (nameof(ReleaseDate), false, s => s.ReleaseDate),
        (nameof(OriginalReleaseDate), false, s => s.OriginalReleaseDate),
        (nameof(Label), false, s => s.Label),
        (nameof(CatalogNumber), false, s => s.CatalogNumber),
        (nameof(Upc), false, s => s.Upc),
        (nameof(Composer), false, s => s.Composer),
        (nameof(Copyright), false, s => s.Copyright),
        (nameof(ArtistSort), false, s => s.ArtistSort),
        (nameof(AlbumArtistSort), false, s => s.AlbumArtistSort),
        ("Lyrics", false, s => s.Lyrics),
    ];

    /// <summary>The tag set that will land on disk for <paramref name="song"/> under <paramref name="identity"/>.</summary>
    public static WrittenTagSet From(SongMetadata song, AlbumIdentity identity)
    {
        var compilation = identity.IsCompilation;
        var albumArtist = compilation
            ? VariousArtists
            : identity.AlbumArtist.TrimToNull() ?? song.Artist.TrimToNull();

        return new WrittenTagSet(
            Title: song.Title.TrimToNull(),
            // Mirror the writer: ARTIST is the single-value display credit.
            Artist: TagLibLibraryTagWriter.BuildDisplayArtist(song.Artist),
            // Mirror the writer's ARTISTS resolution: the discrete list, else the ';'-join fallback
            // (a credit without ';' yields NO ARTISTS frame, hence null here).
            Artists: song.Artists.TrimToNull() ?? (song.Artist?.Contains(';') == true ? song.Artist.TrimToNull() : null),
            ArtistMusicBrainzIds: song.ArtistMusicBrainzIds.TrimToNull(),
            AlbumArtist: albumArtist,
            Album: identity.Album.TrimToNull(),
            Year: PositiveOrNull(identity.Year),
            TrackNumber: PositiveOrNull(song.TrackNumber),
            DiscNumber: PositiveOrNull(song.DiscNumber),
            TotalDiscs: PositiveOrNull(identity.TotalDiscs),
            Isrc: song.Isrc.TrimToNull(),
            MusicBrainzRecordingId: song.MusicBrainzId.TrimToNull(),
            MusicBrainzReleaseId: identity.MusicBrainzReleaseId.TrimToNull(),
            MusicBrainzReleaseGroupId: identity.MusicBrainzReleaseGroupId.TrimToNull(),
            AlbumArtistMusicBrainzId: compilation
                ? TagLibLibraryTagWriter.VariousArtistsMbid
                : identity.AlbumArtistMusicBrainzId.TrimToNull(),
            ReleaseTypes: identity.ReleaseTypes.TrimToNull(),
            IsCompilation: compilation ? "true" : "false",
            Genre: song.Genre.TrimToNull(),
            ReleaseDate: song.ReleaseDate.TrimToNull(),
            OriginalReleaseDate: song.OriginalReleaseDate.TrimToNull(),
            Label: song.Label.TrimToNull(),
            CatalogNumber: song.CatalogNumber.TrimToNull(),
            Upc: song.Upc.TrimToNull(),
            Composer: song.Composer.TrimToNull(),
            Copyright: song.Copyright.TrimToNull(),
            ArtistSort: song.ArtistSort.TrimToNull(),
            // Mirror the writer: compilations sort under "Various Artists".
            AlbumArtistSort: compilation ? VariousArtists : song.AlbumArtistSort.TrimToNull(),
            Lyrics: HasLyrics(song) ? "present" : null);
    }

    /// <summary>
    /// The source-original baseline for a song's FIRST build, used as the "previous" set so first-build
    /// diffs show enriched-vs-source. Built by overlaying the captured <c>Original*</c> fields onto
    /// <paramref name="current"/>: fields we captured originals for can differ; fields we never captured
    /// an original for (the release-id family) stay equal to current and so never report a spurious
    /// "added" change. Compilation/lyrics presence we also don't reliably know at source, so they track
    /// current too.
    /// </summary>
    public static WrittenTagSet FromOriginal(SongMetadata song, WrittenTagSet current)
    {
        if (!song.OriginalMetadataCaptured)
        {
            // Nothing captured (shouldn't happen on a matched/built song) — treat current as the
            // baseline so the first build reports no changes rather than a flood of null→value.
            return current;
        }

        var albumArtist = song.OriginalIsCompilation
            ? VariousArtists
            : song.OriginalAlbumArtist.TrimToNull() ?? song.OriginalArtist.TrimToNull();

        return current with
        {
            Title = song.OriginalTitle.TrimToNull(),
            Artist = song.OriginalArtist.TrimToNull(),
            Artists = song.OriginalArtists.TrimToNull(),
            AlbumArtist = albumArtist,
            Album = song.OriginalAlbum.TrimToNull(),
            Year = PositiveOrNull(song.OriginalYear),
            TrackNumber = PositiveOrNull(song.OriginalTrackNumber),
            DiscNumber = PositiveOrNull(song.OriginalDiscNumber),
            TotalDiscs = PositiveOrNull(song.OriginalTotalDiscs),
            Isrc = song.OriginalIsrc.TrimToNull(),
            MusicBrainzRecordingId = song.OriginalMusicBrainzId.TrimToNull(),
            ReleaseTypes = song.OriginalReleaseTypes.TrimToNull(),
            IsCompilation = song.OriginalIsCompilation ? "true" : "false",
            // MusicBrainzReleaseId / ReleaseGroupId / AlbumArtistMusicBrainzId / ArtistMusicBrainzIds /
            // Lyrics: no captured original — left equal to `current` so they don't report a change on
            // first build.
        };
    }

    /// <summary>
    /// Field-level changes from <paramref name="previous"/> to <paramref name="current"/>. Null/empty
    /// are treated as equal, so a no-op re-tag (e.g. FLAC padding rewrite) yields an empty list.
    /// </summary>
    public static IReadOnlyList<(string Field, string? Old, string? New, bool IsAlbumIdentity)> Diff(
        WrittenTagSet previous, WrittenTagSet current)
    {
        var changes = new List<(string, string?, string?, bool)>();
        foreach (var (name, isAlbumIdentity, get) in Fields)
        {
            var oldValue = get(previous).TrimToNull();
            var newValue = get(current).TrimToNull();
            if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
            {
                changes.Add((name, oldValue, newValue, isAlbumIdentity));
            }
        }

        return changes;
    }

    private static bool HasLyrics(SongMetadata song)
        => !string.IsNullOrWhiteSpace(song.EffectiveSyncedLyrics) || !string.IsNullOrWhiteSpace(song.EffectivePlainLyrics);

    private static string? PositiveOrNull(int? value) => value is > 0 ? value.Value.ToString() : null;
}
