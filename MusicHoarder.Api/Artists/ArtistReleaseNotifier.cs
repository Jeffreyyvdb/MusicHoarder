using MusicHoarder.Api.History;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Notifications;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Artists;

public interface IArtistReleaseNotifier
{
    Task NotifyAsync(NewReleaseNotice notice, CancellationToken ct);
}

/// <summary>
/// Tells the owner a followed artist put something out, in every browser and app they enabled
/// notifications in (the same ones chat reaches). A no-op where notifications are switched off.
/// </summary>
public sealed class ArtistReleaseNotifier(IPushDispatcher dispatcher) : IArtistReleaseNotifier
{
    public async Task NotifyAsync(NewReleaseNotice notice, CancellationToken ct)
    {
        var kind = notice.Kind == ArtistReleaseKinds.Ep ? "EP" : ArtistDiscography.WireKind(notice.Kind);
        var release = $"{notice.Title} ({kind})";
        var body = notice.Queued
            ? $"{release} — downloading {ActivityText.Plural(notice.TracksQueued, "track")}"
            : release;
        await dispatcher.SendAsync(
            new PushNotification(
                "release",
                notice.OwnerUserId,
                $"New from {notice.ArtistName}",
                body,
                $"/library?artist={Uri.EscapeDataString(notice.ArtistName)}",
                $"release-{TitleNormalizer.NormalizeForSearch(notice.ArtistName)}-{TitleNormalizer.NormalizeForSearch(notice.Title)}",
                TimeSpan.FromDays(3),
                Urgent: false)
            {
                AppBody = release,
            },
            ct);
    }
}
