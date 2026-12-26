using System.Text.Json;
using MusicHoarder.Api.Enrichment;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Enrichment;

public class WinningCandidateApplierTests
{
    [Fact]
    public void TryApply_CandidateStoredWithAChartTagAsGenre_AppliesOnlyTheGenres()
    {
        var song = NewSong(artist: "Lord Huron", title: "The Night We Met");
        song.MatchedBy = "MusicBrainzWeb";
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.MusicBrainzWeb,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = """{"Title":"The Night We Met","MatchWarnings":[],"Genre":"Offizielle Charts; Indie Folk"}""",
        });

        Assert.True(WinningCandidateApplier.TryApply(song));
        Assert.Equal("Indie Folk", song.Genre);
    }

    [Fact]
    public void TryApply_CandidateStoredWithACollabAlbumArtist_AppliesTheLead()
    {
        // A NeedsReview candidate stored before the MusicBrainz mapping fix still says album artist
        // "Hef met Jayh"; approving it must not write (and lock) the collab's own folder.
        var song = NewSong(artist: "Hef met Jayh", title: "Track");
        song.MatchedBy = "MusicBrainzWeb";
        song.EnrichmentStatus = EnrichmentStatus.NeedsReview;
        var candidate = new EnrichmentProviderResult(
            Artist: "Hef met Jayh", AlbumArtist: "Hef met Jayh", Title: "Track", Year: 2020, TrackNumber: 1,
            MusicBrainzId: "rec-1", MusicBrainzReleaseId: null, SpotifyId: null, AcoustIdTrackId: null, Isrc: null,
            MatchedBy: "MusicBrainzWeb", MatchConfidence: 0.8, MatchWarnings: [],
            RecommendedStatus: EnrichmentStatus.NeedsReview, Artists: "Hef;Jayh");
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.MusicBrainzWeb,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = JsonSerializer.Serialize(candidate),
        });

        Assert.True(WinningCandidateApplier.TryApply(song));
        Assert.Equal("Hef", song.AlbumArtist);
        Assert.Equal("Hef met Jayh", song.Artist);
    }

    [Fact]
    public void TryApply_CarriesEveryCandidateFieldOntoTheSong()
    {
        // Pins the provider-candidate -> song field mapping.
        var song = NewSong(artist: "Original Artist", title: "Original Title");
        song.MatchedBy = "MusicBrainzWeb";
        song.MatchConfidence = 0.91;
        song.EnrichmentStatus = EnrichmentStatus.NeedsReview;

        var candidate = new EnrichmentProviderResult(
            Artist: "New Artist",
            AlbumArtist: "New Album Artist",
            Title: "New Title",
            Year: 1999,
            TrackNumber: 7,
            MusicBrainzId: "mb-track",
            MusicBrainzReleaseId: "mb-release",
            SpotifyId: "sp-track",
            AcoustIdTrackId: "acoust-track",
            Isrc: "USRC12345678",
            MatchedBy: "MusicBrainzWeb",
            MatchConfidence: 0.91,
            MatchWarnings: ["duration_mismatch", "low_confidence"],
            RecommendedStatus: EnrichmentStatus.NeedsReview,
            Album: "New Album",
            Artists: "New Artist;Guest",
            ArtistMusicBrainzIds: "mb-a1;mb-a2",
            AlbumArtistMusicBrainzId: "mb-albumartist",
            MusicBrainzReleaseGroupId: "mb-rg",
            DiscNumber: 2,
            TotalDiscs: 3,
            TotalTracks: 12,
            IsCompilation: true,
            ReleaseTypePrimary: "album",
            ReleaseTypes: "album; compilation",
            Genre: "Indie Folk",
            ReleaseDate: "1999-01-02",
            OriginalReleaseDate: "1998-03-04",
            Label: "New Label",
            CatalogNumber: "CAT-1",
            Upc: "0123456789012",
            Composer: "New Composer",
            Copyright: "1999 New Label",
            ArtistSort: "Artist, New",
            AlbumArtistSort: "Album Artist, New");

        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.MusicBrainzWeb,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = JsonSerializer.Serialize(candidate),
        });

        var applied = WinningCandidateApplier.TryApply(song);

        Assert.True(applied);
        Assert.Equal("New Artist", song.Artist);
        Assert.Equal("New Album Artist", song.AlbumArtist);
        Assert.Equal("New Title", song.Title);
        Assert.Equal("New Album", song.Album);
        Assert.Equal(1999, song.Year);
        Assert.Equal(7, song.TrackNumber);
        Assert.Equal("New Artist;Guest", song.Artists);
        Assert.Equal("mb-a1;mb-a2", song.ArtistMusicBrainzIds);
        Assert.Equal(2, song.DiscNumber);
        Assert.Equal(3, song.TotalDiscs);
        Assert.Equal(12, song.TotalTracks);
        Assert.True(song.IsCompilation);
        Assert.Equal("album", song.ReleaseTypePrimary);
        Assert.Equal("album; compilation", song.ReleaseTypes);
        Assert.Equal("mb-track", song.MusicBrainzId);
        Assert.Equal("mb-release", song.MusicBrainzReleaseId);
        Assert.Equal("mb-rg", song.MusicBrainzReleaseGroupId);
        Assert.Equal("mb-albumartist", song.AlbumArtistMusicBrainzId);
        Assert.Equal("sp-track", song.SpotifyId);
        Assert.Equal("acoust-track", song.AcoustIdTrackId);
        Assert.Equal("USRC12345678", song.Isrc);
        Assert.Equal("Indie Folk", song.Genre);
        Assert.Equal("1999-01-02", song.ReleaseDate);
        Assert.Equal("1998-03-04", song.OriginalReleaseDate);
        Assert.Equal("New Label", song.Label);
        Assert.Equal("CAT-1", song.CatalogNumber);
        Assert.Equal("0123456789012", song.Upc);
        Assert.Equal("New Composer", song.Composer);
        Assert.Equal("1999 New Label", song.Copyright);
        Assert.Equal("Artist, New", song.ArtistSort);
        Assert.Equal("Album Artist, New", song.AlbumArtistSort);
        Assert.Equal("MusicBrainzWeb", song.MatchedBy);
        Assert.Equal(0.91, song.MatchConfidence);
        // Winning-candidate application always promotes the row to Matched regardless of the
        // candidate's own RecommendedStatus.
        Assert.Equal(EnrichmentStatus.Matched, song.EnrichmentStatus);
        Assert.NotNull(song.MatchWarnings);
        Assert.Contains("duration_mismatch", song.MatchWarnings);
        Assert.Contains("low_confidence", song.MatchWarnings);
    }

    [Fact]
    public void TryApply_NoMatchingAttempt_ReturnsFalse()
    {
        var song = NewSong();
        song.MatchedBy = "SpotifyAPI";
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.AcoustID,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = "{}",
        });

        Assert.False(WinningCandidateApplier.TryApply(song));
    }

    [Fact]
    public void TryApply_AttemptHasNoJson_ReturnsFalse()
    {
        var song = NewSong();
        song.MatchedBy = "SpotifyAPI";
        song.ProviderAttempts.Add(new SongProviderAttempt
        {
            Provider = EnrichmentProvider.SpotifyAPI,
            Status = ProviderAttemptStatus.Matched,
            AttemptedAtUtc = DateTime.UtcNow,
            MatchedDataJson = null,
        });

        Assert.False(WinningCandidateApplier.TryApply(song));
    }

    private static SongMetadata NewSong(string artist = "Original Artist", string title = "Original Title") =>
        TestSongs.New("/x.mp3", title, artist, status: EnrichmentStatus.NeedsReview);
}
