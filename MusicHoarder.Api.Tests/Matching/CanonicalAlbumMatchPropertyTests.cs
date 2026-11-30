using CsCheck;
using MusicHoarder.Api.Matching;

namespace MusicHoarder.Api.Tests.Matching;

public class CanonicalAlbumMatchPropertyTests
{
    private const double Threshold = 85;

    // Two alphabets with no letter in common, so a name drawn from one never resembles a name from the other.
    private static readonly Gen<string> OwnWord = Gen.String[Gen.Char['a', 'm'], 3, 8];
    private static readonly Gen<string> StrangerWord = Gen.String[Gen.Char['n', 'z'], 3, 8];

    private static Gen<string> Phrase(Gen<string> word) => word.Array[1, 3].Select(words => string.Join(' ', words));

    [Fact]
    [Trait("Regression", "b1ace81a")]
    public void A_candidate_titled_unlike_the_owned_album_never_matches_even_by_the_same_artist_with_the_same_tracks()
    {
        Gen.Select(Phrase(OwnWord), Phrase(StrangerWord), Phrase(OwnWord), Phrase(OwnWord).Array[1, 4])
            .Sample((album, candidateTitle, artist, tracks) =>
                Assert.False(CanonicalAlbumMatch.IsSameAlbum(
                    album, artist, tracks, candidateTitle, artist, tracks, Threshold, Threshold)));
    }

    [Fact]
    [Trait("Regression", "b1ace81a")]
    public void A_short_name_inside_a_longer_word_is_not_the_same_artist()
    {
        Gen.Select(Gen.String[Gen.Char['a', 'm'], 2, 3], StrangerWord, StrangerWord)
            .Sample((name, suffix, otherWord) =>
            {
                Assert.False(CanonicalAlbumMatch.SameArtist(name, $"{otherWord} {name}{suffix}", Threshold));
                Assert.False(CanonicalAlbumMatch.SameArtist(name, $"{name}{suffix} {otherWord}", Threshold));
            });
    }

    [Fact]
    [Trait("Regression", "b1ace81a")]
    public void A_title_track_alone_never_proves_a_strangers_album()
    {
        Gen.Select(Phrase(OwnWord), Phrase(OwnWord), Phrase(StrangerWord))
            .Sample((album, artist, strangerArtist) =>
            {
                Assert.False(CanonicalAlbumMatch.SharesATrack(album, [album], [album], Threshold));
                Assert.False(CanonicalAlbumMatch.IsSameAlbum(
                    album, artist, [album], album, strangerArtist, [album], Threshold, Threshold));
            });
    }
}
