namespace MusicHoarder.Api.Persistence;

/// <summary>
/// One saved instance setting. Instance-wide: no owner and no query filter. A setting's kind decides
/// which column holds it, and the other stays null: a credential goes in <see cref="SecretValue"/>,
/// which is encrypted at rest, so a lost key ring loses secrets only.
/// </summary>
public class InstanceSetting
{
    /// <summary>The configuration path, e.g. <c>Navidrome:BaseUrl</c>.</summary>
    public string Key { get; set; } = string.Empty;

    public string? Value { get; set; }

    /// <summary>Reads null when the key ring that encrypted it is gone.</summary>
    public string? SecretValue { get; set; }

    /// <summary>
    /// For credentials paired with a configurable endpoint URL, the normalized origin
    /// (<c>scheme://host[:port]</c>) the credential was saved for. Enforced on save and at startup so
    /// a saved key is never sent to a different host.
    /// </summary>
    public string? BoundOrigin { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
