using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Helpers shared by <see cref="SongsEndpoints"/> and <see cref="AlbumsEndpoints"/> so manual
/// metadata normalization, artist-credit resets, enrichment promotion, and approval locking stay
/// consistent across single-song and bulk-album edits.
/// </summary>
internal static class MetadataEditEndpointHelpers
{
    /// <summary>A person's artist name, on every field that credits one.</summary>
    public static void SetArtist(SongMetadata song, string? artist)
    {
        if (string.Equals(artist, song.Artist, StringComparison.Ordinal)) return;
        song.Artist = artist;
        // The ARTISTS tag is written from this list, so the old names would live on in players
        // that read it. Not cleared: the credit healer refills an empty list from the old match.
        song.Artists = artist;
        song.ArtistMusicBrainzIds = null;
    }

    public static void ApplyManualMetadataEdit(
        SongMetadata song,
        string? artist = null,
        string? albumArtist = null,
        string? album = null,
        int? year = null,
        bool clearYear = false,
        string? genre = null,
        string? title = null,
        int? trackNumber = null,
        bool clearTrackNumber = false,
        int? discNumber = null,
        bool clearDiscNumber = false,
        int? totalDiscs = null,
        bool clearTotalDiscs = false,
        string? composer = null,
        string? label = null,
        string? catalogNumber = null,
        string? releaseDate = null,
        string? artistSort = null,
        string? albumArtistSort = null,
        bool? isCompilation = null)
    {
        song.CaptureOriginalMetadata();

        if (title is not null)
            song.Title = title.TrimToNull();
        if (artist is not null)
            SetArtist(song, artist.TrimToNull());
        if (albumArtist is not null)
            song.AlbumArtist = albumArtist.TrimToNull();
        if (album is not null)
            song.Album = album.TrimToNull();
        if (clearYear)
            song.Year = null;
        else if (year.HasValue)
            song.Year = year.Value;
        if (clearTrackNumber)
            song.TrackNumber = null;
        else if (trackNumber.HasValue)
            song.TrackNumber = trackNumber.Value;
        if (clearDiscNumber)
            song.DiscNumber = null;
        else if (discNumber.HasValue)
            song.DiscNumber = discNumber.Value;
        if (clearTotalDiscs)
            song.TotalDiscs = null;
        else if (totalDiscs.HasValue)
            song.TotalDiscs = totalDiscs.Value;
        if (genre is not null)
            song.Genre = genre.TrimToNull();
        if (composer is not null)
            song.Composer = composer.TrimToNull();
        if (label is not null)
            song.Label = label.TrimToNull();
        if (catalogNumber is not null)
            song.CatalogNumber = catalogNumber.TrimToNull();
        if (releaseDate is not null)
            song.ReleaseDate = releaseDate.TrimToNull();
        if (artistSort is not null)
            song.ArtistSort = artistSort.TrimToNull();
        if (albumArtistSort is not null)
            song.AlbumArtistSort = albumArtistSort.TrimToNull();
        if (isCompilation.HasValue)
            song.IsCompilation = isCompilation.Value;

        // The lock below keeps enrichment away, and only matched tracks are built: a track nobody had
        // matched yet would otherwise never reach the library.
        if (song.EnrichmentStatus != EnrichmentStatus.Matched)
        {
            song.EnrichmentStatus = EnrichmentStatus.Matched;
            song.EnrichmentError = null;
            song.ResetLibraryBuild();
        }
        song.LockManualApproval();
    }
}
