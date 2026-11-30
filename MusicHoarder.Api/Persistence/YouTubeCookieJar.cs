namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The YouTube cookies the admin uploaded for yt-dlp, as Netscape cookies.txt text. A single
/// instance-wide row (no owner, no query filter): yt-dlp runs for the instance, not for an account.
/// <see cref="Content"/> is encrypted at rest.
/// </summary>
public class YouTubeCookieJar
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public string Content { get; set; } = string.Empty;

    public DateTime UploadedAtUtc { get; set; }

    /// <summary>Set when a yt-dlp run wrote refreshed cookies back; null until then.</summary>
    public DateTime? RefreshedAtUtc { get; set; }
}
