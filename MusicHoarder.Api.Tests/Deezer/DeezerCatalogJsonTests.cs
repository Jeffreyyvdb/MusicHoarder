using MusicHoarder.Api.Deezer;

namespace MusicHoarder.Api.Tests.Deezer;

/// <summary>
/// <see cref="DeezerCatalogJson"/> straight from response bodies, no HTTP. The end-to-end field
/// rules are pinned through the service in <see cref="DeezerCatalogResponseParsingTests"/>; these
/// cover what the mapper decides on its own: the quota-error shape, the malformed-body contract of
/// every reader, the id number/string rule and the search-vs-detail split.
/// </summary>
public class DeezerCatalogJsonTests
{
    [Theory]
    [InlineData("""{ "error": { "code": 4 } }""", true)]
    [InlineData("""{ "error": { "type": "Exception", "message": "Quota limit exceeded", "code": 4 } }""", true)]
    [InlineData("""{ "error": { "code": 800 } }""", false)]
    [InlineData("""{ "error": { "code": "4" } }""", false)]
    [InlineData("""{ "error": 4 }""", false)]
    [InlineData("""{ "code": 4 }""", false)]
    [InlineData("""[ { "error": { "code": 4 } } ]""", false)]
    [InlineData("""{ "id": 1, "title": "a track" }""", false)]
    [InlineData("not json", false)]
    [InlineData("", false)]
    public void IsQuotaError_MatchesOnlyTheCode4ErrorObject(string body, bool expected)
    {
        Assert.Equal(expected, DeezerCatalogJson.IsQuotaError(body));
    }

    [Fact]
    public void EveryReader_TurnsAMalformedBodyIntoEmptyOrNull()
    {
        const string broken = "{ \"data\": [";

        Assert.Empty(DeezerCatalogJson.ParseSearchResponse(broken));
        Assert.Null(DeezerCatalogJson.ParseTrackDetail(broken));
        Assert.Null(DeezerCatalogJson.ParseFirstAlbumId(broken));
        Assert.Empty(DeezerCatalogJson.ParseAlbumCandidates(broken));
        Assert.Null(DeezerCatalogJson.ParseAlbum(broken));
        Assert.Empty(DeezerCatalogJson.ParseArtistCandidates(broken));
    }

    [Theory]
    [InlineData("""{ "id": 3135556, "title": "t" }""", "3135556")]
    [InlineData("""{ "id": 9007199254740993, "title": "t" }""", "9007199254740993")]
    [InlineData("""{ "id": "abc", "title": "t" }""", "abc")]
    public void Ids_AreReadFromANumberOrAString(string body, string expected)
    {
        Assert.Equal(expected, DeezerCatalogJson.ParseTrackDetail(body)?.Id);
        Assert.Equal(expected, DeezerCatalogJson.ParseAlbum(body)?.Id);
    }

    [Theory]
    [InlineData("""{ "id": null }""")]
    [InlineData("""{ "id": "" }""")]
    [InlineData("""{ "id": [] }""")]
    public void TrackDetail_WithoutAUsableId_IsNull(string body)
    {
        Assert.Null(DeezerCatalogJson.ParseTrackDetail(body));
    }

    [Fact]
    public void CoverPreviewAndExplicit_AreReadFromTheSearchItemAndTheDetail()
    {
        const string payload = """
            { "id": 7, "title": "T", "duration": 30, "preview": "https://cdnt-preview.dzcdn.net/clip.mp3?hdnea=x",
              "explicit_lyrics": true, "artist": { "name": "A" },
              "album": { "title": "B", "cover_medium": "https://img/medium.jpg", "cover_big": "https://img/big.jpg" } }
            """;

        var hit = Assert.Single(DeezerCatalogJson.ParseSearchResponse($$"""{ "data": [ {{payload}} ] }"""));
        var detail = DeezerCatalogJson.ParseTrackDetail(payload)!;

        foreach (var track in new[] { hit, detail })
        {
            Assert.Equal("https://img/medium.jpg", track.CoverUrl);
            Assert.Equal("https://cdnt-preview.dzcdn.net/clip.mp3?hdnea=x", track.PreviewUrl);
            Assert.True(track.Explicit);
        }
    }

    [Fact]
    public void Cover_FallsBackToTheBigOne_AndMissingFieldsAreNullAndFalse()
    {
        var bigOnly = DeezerCatalogJson.ParseTrackDetail("""{ "id": 7, "album": { "cover_big": "https://img/big.jpg" } }""")!;
        Assert.Equal("https://img/big.jpg", bigOnly.CoverUrl);

        var bare = DeezerCatalogJson.ParseTrackDetail("""{ "id": 7, "preview": "", "explicit_lyrics": false }""")!;
        Assert.Null(bare.CoverUrl);
        Assert.Null(bare.PreviewUrl);
        Assert.False(bare.Explicit);
    }

    [Fact]
    public void NonIntegralNumericId_ThrowsToday()
    {
        // GetInt64 throws FormatException on a number it cannot hold, and the readers only catch
        // JsonException. Pinned as it stands; see the PR's "Found while refactoring".
        Assert.Throws<FormatException>(() => DeezerCatalogJson.ParseTrackDetail("""{ "id": 1.5 }"""));
    }

    [Fact]
    public void SearchHit_AndFullDetail_ReadTheSamePayloadDifferently()
    {
        const string payload = """
            { "id": 1, "title": "T", "duration": 30, "isrc": "X", "release_date": "1999-12-31",
              "track_position": 2, "artist": { "name": "A" }, "album": { "title": "B" },
              "contributors": [ { "name": "A" }, { "name": "C" } ] }
            """;

        var hit = Assert.Single(DeezerCatalogJson.ParseSearchResponse($$"""{ "data": [ {{payload}} ] }"""));
        var detail = DeezerCatalogJson.ParseTrackDetail(payload);

        Assert.Equal(new DeezerCatalogTrack("1", "T", "A", "B", null, null, 30_000, null, Artists: null), hit);
        Assert.Equal(new DeezerCatalogTrack("1", "T", "A", "B", 1999, 2, 30_000, "X", Artists: "A; C"), detail);
    }

    [Fact]
    public void FirstAlbumId_AndAlbumCandidates_ReadTheSameSearchBody()
    {
        const string body = """{ "data": [ { "title": "no id" }, { "id": "42", "title": "Hit", "artist": { "name": "Art" } } ] }""";

        Assert.Equal("42", DeezerCatalogJson.ParseFirstAlbumId(body));
        Assert.Equal([new DeezerAlbumCandidate("42", "Hit", "Art")], DeezerCatalogJson.ParseAlbumCandidates(body));
    }

    [Fact]
    public void SearchHit_ReadsTheAlbumAndArtistIds()
    {
        const string body = """
            { "data": [ { "id": 3135553, "title": "One More Time", "duration": 320, "explicit_lyrics": false,
              "artist": { "id": 27, "name": "Daft Punk" },
              "album": { "id": 302127, "title": "Discovery", "cover_medium": "https://cdn/m.jpg" } } ] }
            """;

        var hit = Assert.Single(DeezerCatalogJson.ParseSearchResponse(body));

        Assert.Equal(("302127", "27"), (hit.AlbumId, hit.ArtistId));
    }

    [Fact]
    public void AlbumCandidates_ReadWhatAResultRowShows()
    {
        const string body = """
            { "data": [ { "id": 96126, "title": "Thriller", "cover_medium": "https://cdn/m.jpg", "cover_big": "https://cdn/b.jpg",
              "nb_tracks": 9, "record_type": "album", "explicit_lyrics": true,
              "artist": { "id": 259, "name": "Michael Jackson" } } ] }
            """;

        var candidate = Assert.Single(DeezerCatalogJson.ParseAlbumCandidates(body));

        Assert.Equal(new DeezerAlbumCandidate("96126", "Thriller", "Michael Jackson", "259", "https://cdn/b.jpg", "album", 9, true), candidate);
    }

    [Fact]
    public void Album_ReadsIdentityKindDateAndTrackCount_AndTheEmbeddedListHasNoDiscOrPosition()
    {
        const string body = """
            { "id": 302127, "title": "Discovery", "nb_tracks": 14, "release_date": "2001-03-07", "record_type": "album",
              "explicit_lyrics": true, "cover_xl": "https://cdn/xl.jpg",
              "artist": { "id": 27, "name": "Daft Punk" },
              "tracks": { "data": [
                { "id": 3135553, "title": "One More Time", "duration": 320, "explicit_lyrics": false, "preview": "https://p/1.mp3",
                  "artist": { "id": 27, "name": "Daft Punk" } },
                { "id": 3135554, "title": "Aerodynamic", "duration": 212, "artist": { "id": 27, "name": "Daft Punk" } } ] } }
            """;

        var album = DeezerCatalogJson.ParseAlbum(body)!;

        Assert.Equal(("27", "album", new DateOnly(2001, 3, 7), true, 14), (album.ArtistId, album.RecordType, album.ReleaseDate, album.Explicit, album.TrackCount));
        Assert.Equal([(1, 1, "27", true), (1, 2, "27", false)], album.Tracks.Select(t => (t.DiscNumber, t.TrackNumber, t.ArtistId, t.HasPreview)));
    }

    [Fact]
    public void AlbumTracksPage_CarriesDiscAndPosition_AndWhetherAnotherPageFollows()
    {
        const string body = """
            { "data": [
              { "id": 7, "title": "A", "duration": 100, "track_position": 1, "disk_number": 2, "explicit_lyrics": true, "preview": "https://p/7.mp3",
                "artist": { "id": 9, "name": "X" } } ],
              "total": 26, "next": "https://api.deezer.com/album/1/tracks?index=100" }
            """;

        var (tracks, hasNext) = DeezerCatalogJson.ParseAlbumTracksPage(body)!.Value;

        Assert.True(hasNext);
        Assert.Equal(new DeezerAlbumTrackItem(2, 1, "A", 100_000, "7", "X", "9", true, true), Assert.Single(tracks));
    }

    [Fact]
    public void AlbumTracksPage_IsNullForAnErrorBody() =>
        Assert.Null(DeezerCatalogJson.ParseAlbumTracksPage("""{ "error": { "code": 800 } }"""));
}
