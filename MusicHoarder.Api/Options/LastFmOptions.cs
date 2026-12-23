using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Options;

/// <summary>
/// Instance-wide Last.fm application credentials. Admins configure these in Keys and integrations
/// (or pin them via <c>LastFm__ApiKey</c> / <c>LastFm__ApiSecret</c>) so any non-demo user can
/// connect their own Last.fm account for scrobbling.
/// </summary>
public class LastFmOptions
{
    public const string SectionName = "LastFm";

    /// <summary>Last.fm API key from https://www.last.fm/api/account/create.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Last.fm shared secret used to sign authenticated API requests.</summary>
    public string ApiSecret { get; set; } = string.Empty;

    /// <summary>Last.fm Web Services API endpoint. Overridable for testing.</summary>
    public string ApiBaseUrl { get; set; } = "https://ws.audioscrobbler.com/2.0/";

    /// <summary>Last.fm web authorization URL. Overridable for testing.</summary>
    public string AuthBaseUrl { get; set; } = "https://www.last.fm/api/auth/";

    /// <summary>Per-request HTTP timeout for Last.fm and ListenBrainz scrobble calls.</summary>
    [Range(5, 120)]
    public int RequestTimeoutSeconds { get; set; } = 15;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ApiSecret);
}
