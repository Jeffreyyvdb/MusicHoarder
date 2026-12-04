using MusicHoarder.Api.Spotify;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyLikeMirrorRuleTests
{
    [Theory]
    [InlineData(true, null, SpotifyLikeAction.Save)]
    [InlineData(true, false, SpotifyLikeAction.Save)]
    [InlineData(true, true, SpotifyLikeAction.None)]
    [InlineData(false, true, SpotifyLikeAction.Remove)]
    [InlineData(false, false, SpotifyLikeAction.None)]
    [InlineData(false, null, SpotifyLikeAction.None)]
    public void Decide_follows_the_merge_base(bool mhLiked, bool? mergeBase, SpotifyLikeAction expected) =>
        Assert.Equal(expected, SpotifyLikeMirrorRule.Decide(mhLiked, mergeBase));
}
