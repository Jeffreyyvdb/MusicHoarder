using MusicHoarder.Api.Discover;

namespace MusicHoarder.Api.Library;

/// <summary>A Spotify track id as list exports write it: bare, as a URI or as a link.</summary>
internal static class SpotifyTrackIds
{
    private const string UriPrefix = "spotify:track:";
    private const string LinkMarker = "open.spotify.com/";

    public static string? From(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 256)
            return null;

        if (text.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
            text = text[UriPrefix.Length..];
        else if (text.Contains(LinkMarker, StringComparison.OrdinalIgnoreCase))
        {
            var segments = text.Split('?', '#')[0].TrimEnd('/').Split('/');
            if (segments.Length < 2 || !segments[^2].Equals("track", StringComparison.OrdinalIgnoreCase))
                return null;
            text = segments[^1];
        }

        return ArchiveFormat.IsSpotifyId(text) ? text : null;
    }
}
