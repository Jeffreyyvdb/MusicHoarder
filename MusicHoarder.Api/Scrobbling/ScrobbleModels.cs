using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;

namespace MusicHoarder.Api.Scrobbling;

public sealed record ScrobbleTrackPayload(
    int SongId,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    int? TrackNumber,
    int? DurationSeconds,
    string? MusicBrainzRecordingId,
    string? MusicBrainzReleaseId)
{
    public static ScrobbleTrackPayload From(SongScrobbleRef song) => new(
        song.Id,
        song.Title,
        string.IsNullOrWhiteSpace(song.Artist) ? "Unknown Artist" : song.Artist,
        song.Album,
        song.AlbumArtist,
        song.TrackNumber,
        song.DurationSeconds,
        song.MusicBrainzRecordingId,
        song.MusicBrainzReleaseId);

    public static ScrobbleTrackPayload From(ScrobbleOutboxItem item) => new(
        item.SongId,
        item.Title,
        item.Artist,
        item.Album,
        item.AlbumArtist,
        item.TrackNumber,
        item.DurationSeconds,
        item.MusicBrainzRecordingId,
        item.MusicBrainzReleaseId);
}

public enum ScrobbleDeliveryOutcomeKind
{
    Delivered,
    TransientFailure,
    PermanentFailure,
}

public sealed record ScrobbleDeliveryOutcome(
    ScrobbleDeliveryOutcomeKind Kind,
    string? ErrorMessage = null,
    TimeSpan? RetryAfter = null)
{
    public static ScrobbleDeliveryOutcome Ok() => new(ScrobbleDeliveryOutcomeKind.Delivered);

    public static ScrobbleDeliveryOutcome Transient(string message, TimeSpan? retryAfter = null) =>
        new(ScrobbleDeliveryOutcomeKind.TransientFailure, message, retryAfter);

    public static ScrobbleDeliveryOutcome Permanent(string message) =>
        new(ScrobbleDeliveryOutcomeKind.PermanentFailure, message);
}

public sealed record ScrobbleConnectionTestResult(bool Ok, string? Username, string? Error);

public sealed record LastFmSessionResult(bool Ok, string? SessionKey, string? Username, string? Error);

public sealed record NowPlayingWorkItem(Guid UserId, ScrobbleTrackPayload Track);

public sealed record ScrobbleSubmission(ScrobbleTrackPayload Track, DateTime PlayedAtUtc);
