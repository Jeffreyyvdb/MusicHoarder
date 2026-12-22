using CsCheck;
using MusicHoarder.Api.Download;

namespace MusicHoarder.Api.Tests.Download;

public class MusicVideoCandidateRankerPropertyTests
{
    private static readonly Gen<string> SongArtist = Gen.OneOf("Offset", "Kanye West", "Juice WRLD", "Pusha T", "Tyler, The Creator", "Clipse, Pusha T & Malice");

    private static readonly Gen<string> SongTitle = Gen.OneOf("Trickin'", "Stronger", "Hotline Bling", "Sicko Mode", "Grindin'", "Earfquake");

    private static readonly Gen<string> OtherArtist =
        Gen.Select(Gen.Char['A', 'Z'], Gen.String[Gen.Char['a', 'z'], 2, 8], (head, tail) => head + tail);

    private static readonly Gen<string> ChannelSuffix = Gen.OneOf("", "VEVO", " - Topic", "Official", " Music");

    [Fact]
    [Trait("Regression", "#780")]
    public void A_video_whose_title_and_channel_name_none_of_the_songs_artists_never_ranks()
    {
        Gen.Select(SongArtist, SongTitle, OtherArtist, ChannelSuffix)
            .Where((artist, _, other, _) => !artist.Split([' ', ',', '&'], StringSplitOptions.RemoveEmptyEntries)
                .Any(word => word.Equals(other, StringComparison.OrdinalIgnoreCase)))
            .Sample((artist, title, other, channelSuffix) =>
            {
                var video = new MusicVideoDownloader.SearchCandidate("x", $"{other} - {title} (Official Music Video)", other + channelSuffix, 200);

                Assert.Empty(MusicVideoCandidateRanker.RankCandidates([video], 200_000, MusicVideoCandidateRanker.SongTarget.For(artist, title)));
            });
    }

    [Fact]
    [Trait("Regression", "#780")]
    public void The_same_video_from_the_songs_own_artist_ranks()
    {
        Gen.Select(SongArtist, SongTitle)
            .Sample((artist, title) =>
            {
                var lead = artist.Split(',')[0];
                var video = new MusicVideoDownloader.SearchCandidate("x", $"{lead} - {title} (Official Music Video)", lead + "VEVO", 200);

                Assert.Single(MusicVideoCandidateRanker.RankCandidates([video], 200_000, MusicVideoCandidateRanker.SongTarget.For(artist, title)));
            });
    }
}
