using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Per-user scrobbling preferences and encrypted credentials for Last.fm and ListenBrainz.
/// Scoped by EF global query filter on <see cref="OwnerUserId"/> so each user manages only their
/// own credentials; background workers bypass via <c>IgnoreQueryFilters()</c>.
/// </summary>
public class UserScrobbleSettings
{
    public const string DefaultListenBrainzBaseUrl = "https://api.listenbrainz.org";

    [Key]
    public int Id { get; set; }

    public Guid OwnerUserId { get; set; }

    [MaxLength(256)]
    public string? LastFmUsername { get; set; }

    /// <summary>Encrypted at rest via <see cref="Auth.ISecretColumnProtector"/>. Never returned to clients.</summary>
    public string? LastFmSessionKey { get; set; }

    public DateTime? LastFmConnectedAtUtc { get; set; }

    /// <summary>Optional custom ListenBrainz-compatible server URL (e.g. Maloja/Koito). Null means <see cref="DefaultListenBrainzBaseUrl"/>.</summary>
    [MaxLength(512)]
    public string? ListenBrainzBaseUrl { get; set; }

    /// <summary>Encrypted at rest via <see cref="Auth.ISecretColumnProtector"/>. Never returned to clients.</summary>
    public string? ListenBrainzToken { get; set; }

    [MaxLength(256)]
    public string? ListenBrainzUsername { get; set; }

    public DateTime? ListenBrainzConnectedAtUtc { get; set; }

    /// <summary>When true, starting playback dispatches a best-effort Now Playing update to connected providers.</summary>
    public bool SendNowPlaying { get; set; } = true;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsLastFmConnected => !string.IsNullOrWhiteSpace(LastFmSessionKey);

    public bool IsListenBrainzConnected => !string.IsNullOrWhiteSpace(ListenBrainzToken);

    public bool HasAnyProvider => IsLastFmConnected || IsListenBrainzConnected;

    public string EffectiveListenBrainzBaseUrl =>
        string.IsNullOrWhiteSpace(ListenBrainzBaseUrl)
            ? DefaultListenBrainzBaseUrl
            : ListenBrainzBaseUrl.TrimEnd('/');

    public void ClearLastFm()
    {
        LastFmUsername = null;
        LastFmSessionKey = null;
        LastFmConnectedAtUtc = null;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void ClearListenBrainz()
    {
        ListenBrainzToken = null;
        ListenBrainzUsername = null;
        ListenBrainzBaseUrl = null;
        ListenBrainzConnectedAtUtc = null;
        UpdatedAtUtc = DateTime.UtcNow;
    }
}
