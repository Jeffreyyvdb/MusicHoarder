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
    private const int MaxArtistLength = 60;
    private const int MaxTitleLength = 120;
    private const int MaxEscapedArtistLength = 600;

    public async Task NotifyAsync(NewReleaseNotice notice, CancellationToken ct)
    {
        var kind = notice.Kind == ArtistReleaseKinds.Ep ? "EP" : ArtistDiscography.WireKind(notice.Kind);
        // JSON writes a letter outside ASCII as six bytes, and a push holds about 4,000.
        var artist = notice.ArtistName.Truncate(MaxArtistLength);
        var title = notice.Title.Truncate(MaxTitleLength);
        var release = $"{title} ({kind})";
        var body = notice.Queued
            ? $"{release} — downloading {ActivityText.Plural(notice.TracksQueued, "track")}"
            : release;
        await dispatcher.SendAsync(
            new PushNotification(
                "release",
                notice.OwnerUserId,
                $"New from {artist}",
                body,
                Uri.EscapeDataString(notice.ArtistName) is { Length: <= MaxEscapedArtistLength } escaped
                    ? $"/library?artist={escaped}"
                    : "/library",
                $"release-{TitleNormalizer.NormalizeForSearch(artist)}-{TitleNormalizer.NormalizeForSearch(title)}",
                TimeSpan.FromDays(3),
                Urgent: false)
            {
                AppBody = release,
            },
            ct);
    }
}
