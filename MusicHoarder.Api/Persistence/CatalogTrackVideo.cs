using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// The YouTube video a Deezer catalog track plays from, kept so a song is searched for once. Instance-wide:
/// no owner and no query filter, because which upload is the song does not depend on who listens. The
/// choice is only ever made from what YouTube shows an anonymous visitor.
/// </summary>
public class CatalogTrackVideo
{
    [Key]
    [MaxLength(19)]
    public required string DeezerTrackId { get; set; }

    [MaxLength(32)]
    public required string YouTubeVideoId { get; set; }

    [MaxLength(512)]
    public required string VideoTitle { get; set; }

    public int? DurationMs { get; set; }

    public DateTime ChosenAtUtc { get; set; }
}
