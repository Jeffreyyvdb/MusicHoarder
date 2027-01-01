using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Tests.Artwork;

public class CoverSweepFolderTests
{
    [Fact]
    public void FoldersKeepTheOrderTheyFirstAppearIn_AndDifferByCase()
    {
        var folders = Folders(
            Track(9, "/dest/B/01.mp3"), Track(1, "/dest/A/01.mp3"), Track(2, "/dest/b/01.mp3"), Track(3, "/dest/B/02.mp3"));

        Assert.Equal(["/dest/B", "/dest/A", "/dest/b"], folders.Select(f => f.Path));
        Assert.Equal([9, 3], folders[0].SongIds);
    }

    [Fact]
    public void ATrackWithoutAFolderIsLeftOut() =>
        Assert.Empty(Folders(Track(1, "01.mp3"), Track(2, "/")));

    [Fact]
    public void ASpotifyIdOutranksAReleaseMbid_WhichOutranksTheLowestId()
    {
        var plain = Track(1, "/dest/A/01.mp3");
        var release = Track(3, "/dest/A/03.mp3") with { MusicBrainzReleaseId = "mbid" };
        var spotify = Track(4, "/dest/A/04.mp3") with { SpotifyId = "sp" };
        var second = Track(2, "/dest/A/02.mp3");

        Assert.Equal(spotify, Assert.Single(Folders(plain, release, spotify)).Representative);
        Assert.Equal(release, Assert.Single(Folders(plain, release)).Representative);
        Assert.Equal(plain, Assert.Single(Folders(second, plain)).Representative);
    }

    [Fact]
    public void TheQueryTakesEachIdentifierFromTheFirstTrackThatHasOne_AndNamesFromTheRepresentative()
    {
        var folder = Assert.Single(Folders(
            Track(1, "/dest/A/01.mp3") with { MusicBrainzReleaseId = " ", MusicBrainzReleaseGroupId = "group" },
            Track(2, "/dest/A/02.mp3") with { MusicBrainzReleaseId = "mbid" },
            Track(3, "/dest/A/03.mp3") with { MusicBrainzReleaseId = "later", MusicBrainzReleaseGroupId = "later", SpotifyId = "sp", Album = "Spotify's album", AlbumArtist = "Spotify's artist" },
            Track(4, "/dest/A/04.mp3") with { SpotifyId = "later" }));

        Assert.Equal(new ExternalCoverArtQuery("mbid", "group", "Spotify's artist", "Spotify's album", "sp"), folder.Query);
    }

    [Fact]
    public void OneFlaggedTrackCoversTheFolder()
    {
        var bare = Track(1, "/dest/A/01.mp3");

        Assert.False(Assert.Single(Folders(bare)).IsFlaggedCovered);
        Assert.True(Assert.Single(Folders(bare, Track(2, "/dest/A/02.mp3") with { HasCoverArt = true })).IsFlaggedCovered);
    }

    [Fact]
    public void EmbeddedArtIsReadFromTheSourceUntilItIsReleased()
    {
        var track = Track(1, "/dest/A/01.mp3");

        Assert.Equal("/source/1.mp3", Assert.Single(Folders(track)).EmbeddedArtPath);
        Assert.Equal("/dest/A/01.mp3", Assert.Single(Folders(track with { SourceReleased = true })).EmbeddedArtPath);
    }

    private static List<CoverSweepFolder> Folders(params CoverSweepTrack[] tracks) =>
        CoverSweepFolder.FromTracks(tracks, Path.GetDirectoryName);

    private static CoverSweepTrack Track(int id, string destinationPath) => new(
        id, Guid.Empty, $"/source/{id}.mp3", destinationPath, SourceReleased: false,
        "Album", "Artist", MusicBrainzReleaseId: null, MusicBrainzReleaseGroupId: null, SpotifyId: null, HasCoverArt: false);
}
