namespace MusicHoarder.Api.Spotify;

public enum SpotifyLikeAction { None, Save, Remove }

/// <summary>
/// The one-way merge behind saving MusicHoarder likes to Spotify. Spotify's own state is never read as a
/// like to import: a track the user removed on Spotify while it is still liked here has a base of
/// "liked", so nothing re-saves it, and only a change made here (unlike, then like again) moves it.
/// </summary>
public static class SpotifyLikeMirrorRule
{
    /// <param name="mhLiked">Whether the song is liked in MusicHoarder now.</param>
    /// <param name="mergeBase">The like state last agreed with the current Spotify account, or null when never synced with it.</param>
    public static SpotifyLikeAction Decide(bool mhLiked, bool? mergeBase) => (mhLiked, mergeBase) switch
    {
        (true, not true) => SpotifyLikeAction.Save,
        (false, true) => SpotifyLikeAction.Remove,
        _ => SpotifyLikeAction.None,
    };
}
