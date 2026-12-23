using System.ComponentModel.DataAnnotations;

namespace MusicHoarder.Api.Persistence;

public enum ScrobbleProvider
{
    LastFm = 1,
    ListenBrainz = 2,
}

public enum ScrobbleDeliveryStatus
{
    Pending = 0,
    Delivered = 1,
    Failed = 2,
    Cancelled = 3,
}

/// <summary>
/// Durable outbox entry for one qualified play to be delivered to one external scrobble provider.
/// Metadata is snapshotted at queue time so soft-deleted or edited tracks never corrupt pending
/// deliveries and background workers need no cross-tenant joins.
/// </summary>
public class ScrobbleOutboxItem
{
    private const int MaxErrorLength = 512;

    [Key]
    public long Id { get; set; }

    /// <summary>The listener whose credentials will deliver this scrobble.</summary>
    public Guid UserId { get; set; }

    public ScrobbleProvider Provider { get; set; }

    public int SongId { get; set; }

    [MaxLength(512)]
    public required string Title { get; set; }

    [MaxLength(512)]
    public required string Artist { get; set; }

    [MaxLength(512)]
    public string? Album { get; set; }

    [MaxLength(512)]
    public string? AlbumArtist { get; set; }

    public int? TrackNumber { get; set; }

    public int? DurationSeconds { get; set; }

    [MaxLength(64)]
    public string? MusicBrainzRecordingId { get; set; }

    [MaxLength(64)]
    public string? MusicBrainzReleaseId { get; set; }

    public DateTime PlayedAtUtc { get; set; }

    public ScrobbleDeliveryStatus Status { get; set; } = ScrobbleDeliveryStatus.Pending;

    public int AttemptCount { get; set; }

    public DateTime NextAttemptAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? DeliveredAtUtc { get; set; }

    [MaxLength(MaxErrorLength)]
    public string? LastError { get; set; }

    public void SetError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            LastError = null;
            return;
        }
        var trimmed = message.Trim();
        LastError = trimmed.Length <= MaxErrorLength ? trimmed : trimmed[..MaxErrorLength];
    }
}
